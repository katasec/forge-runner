using System.Net;
using System.Text;
using Azure.Core;
using Azure.Identity;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Runner.Conversations;

namespace ForgeMission.Runner.Tests.Conversations;

/// <summary>One body chunk as the runner sent it.</summary>
internal sealed record SentChunk(Guid ConversationId, ConversationBodyReference Body, ConversationBodyChunk Chunk, string TenantId);

/// <summary>
/// In-memory stand-in for both sides of the runner's conversation traffic (Phase 54 Task 8): it
/// records every chunk and fact in send order and reassembles bodies from the chunks, and — like
/// the Host body route — it serves command bodies and any body the runner already sent (a resume's
/// continuation is the body the runner sent with its hands request).
/// </summary>
internal sealed class FakeConversationBus : IConversationProgressPublisher
{
    private readonly Dictionary<Guid, string> _commandBodies = [];

    /// <summary><see cref="SentChunk"/> and <see cref="ConversationProgress"/> entries, in send order.</summary>
    public List<object> Sent { get; } = [];

    public List<ConversationProgress> Facts => Sent.OfType<ConversationProgress>().ToList();

    public List<SentChunk> Chunks => Sent.OfType<SentChunk>().ToList();
    public List<MissionContentChunkEnvelope> ContentChunks => Sent.OfType<MissionContentChunkEnvelope>().ToList();

    public Task PublishContentChunkAsync(MissionContentChunkEnvelope chunk, string tenantId, CancellationToken ct)
    {
        Sent.Add(chunk with { Bytes = chunk.Bytes.ToArray() });
        return Task.CompletedTask;
    }

    /// <summary>When it returns true for a fact, that publish throws.</summary>
    public Func<ConversationProgress, bool> FailFact { get; set; } = _ => false;
    public Func<ConversationProgress, CancellationToken, Task> BeforePublishAsync { get; set; } = (_, _) => Task.CompletedTask;

    /// <summary>When it returns true for a chunk, that send throws (the process dies mid-body).</summary>
    public Func<ConversationBodyReference, int, bool> FailChunk { get; set; } = (_, _) => false;

    public Task PublishBodyAsync(Guid conversationId, ConversationBody body, string tenantId, CancellationToken ct)
    {
        foreach (var chunk in ConversationBodies.Chunks(body))
            if (FailChunk(body.Reference, chunk.Index))
                throw new InvalidOperationException("Process died between chunks.");
            else
                Sent.Add(new SentChunk(conversationId, body.Reference, chunk with { Bytes = chunk.Bytes.ToArray() }, tenantId));
        return Task.CompletedTask;
    }

    public async Task PublishAsync(ConversationProgress progress, string tenantId, CancellationToken ct)
    {
        await BeforePublishAsync(progress, ct);
        if (FailFact(progress))
            throw new InvalidOperationException("Service Bus unavailable.");
        Sent.Add(progress);
    }

    /// <summary>The text of a body the runner sent, reassembled from its chunks in index order.</summary>
    public string? Text(ConversationBodyReference? reference)
    {
        if (reference is null) return null;
        var bytes = Chunks.Where(c => c.Body.BodyId == reference.BodyId)
            .GroupBy(c => c.Chunk.Index).OrderBy(g => g.Key)
            .SelectMany(g => g.First().Chunk.Bytes.ToArray()).ToArray();
        Assert.Equal(reference.Utf8Bytes, bytes.Length);
        Assert.Equal(reference.Sha256, ConversationBodies.Sha256Hex(bytes));
        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Stores a command body the Host would hold and returns its reference.</summary>
    public ConversationBodyReference AddCommandBody(Guid ownerId, string field, string text)
    {
        var body = ConversationBodies.Create(ownerId, field, text);
        _commandBodies[body.Reference.BodyId] = text;
        return body.Reference;
    }

    /// <summary>What the Host body route would return for <paramref name="bodyId"/>, or null.</summary>
    public byte[]? Serve(Guid bodyId)
    {
        if (_commandBodies.TryGetValue(bodyId, out var text)) return Encoding.UTF8.GetBytes(text);
        var chunks = Chunks.Where(c => c.Body.BodyId == bodyId).ToList();
        return chunks.Count == 0 ? null : chunks.GroupBy(c => c.Chunk.Index).OrderBy(g => g.Key)
            .SelectMany(g => g.First().Chunk.Bytes.ToArray()).ToArray();
    }

    /// <summary>The processor's body-read delegate over <see cref="Serve"/>.</summary>
    public Task<string> ReadAsync(ConversationBodyReference reference, CancellationToken ct) =>
        Serve(reference.BodyId) is { } bytes
            ? Task.FromResult(Encoding.UTF8.GetString(bytes))
            : throw new ConversationBodyReadException(ConversationBodyReadFailure.Status, "not found");

    /// <summary>A start command whose goal (and optional earlier turns) are stored bodies.</summary>
    public ConversationCommand Start(DurableMissionLaunch? launch, string goal, MissionHistory history) =>
        Start(launch, goal, missionInput: MissionHistoryJson.Serialize(history));

    /// <summary>A start command whose goal (and optional raw <c>MissionInput</c> body) are stored bodies.</summary>
    public ConversationCommand Start(DurableMissionLaunch? launch, string goal = "hello", string? missionInput = null, Guid? member = null)
    {
        var commandId = Guid.NewGuid();
        return new ConversationCommand(commandId, Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission, "Durable",
            AddCommandBody(commandId, ConversationBodyFields.Goal, goal), [], null, Launch: launch, MemberId: member,
            MissionInput: missionInput is null ? null : AddCommandBody(commandId, ConversationBodyFields.MissionInput, missionInput));
    }

    /// <summary>The ContinueAfterTool command the Host sends for <paramref name="paused"/>'s request.</summary>
    public ConversationCommand Resume(ConversationCommand start, ConversationProgress paused, string? toolContent, bool isError = false)
    {
        var request = paused.MissionHandsRequest!;
        var commandId = ConversationDeterministicIds.MissionHandsContinuation(request.ToolRequestId);
        return start with
        {
            CommandId = commandId,
            Kind = ConversationCommandKind.ContinueAfterTool,
            ToolResult = new ConversationToolResultWire(request.ToolRequestId,
                toolContent is null ? null : AddCommandBody(commandId, ConversationBodyFields.Content, toolContent), isError),
            OpaqueContinuation = paused.OpaqueContinuation,
            ProviderToolCallId = request.ProviderToolCallId,
        };
    }
}

/// <summary>A stand-in Host body route for <see cref="ConversationHostBodyReader"/>: records each
/// request and answers from <paramref name="serve"/> (null → 404), or with <see cref="Status"/>.</summary>
internal sealed class HostBodyRouteHandler(Func<Guid, byte[]?> serve) : HttpMessageHandler
{
    public const string WorkloadToken = "runner-workload-token";
    public const string CredentialError = "Private identity provider failure.";
    public static readonly Guid Audience = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private readonly FakeHostCredential _credential = new();

    public List<HttpRequestMessage> Requests { get; } = [];
    public IReadOnlyList<TokenRequestContext> TokenRequests => _credential.Requests;
    public bool CredentialFails { set => _credential.Fails = value; }
    public HttpStatusCode? Status { get; set; }
    public Exception? Throw { get; set; }
    public Action<HttpResponseMessage>? ConfigureResponse { get; set; }

    public static ConversationHostBodyReader Reader(HostBodyRouteHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://conversation-host.internal") }, handler._credential, Audience);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        if (Throw is not null) throw Throw;
        if (Status is { } status) return Task.FromResult(new HttpResponseMessage(status));
        var bodyId = Guid.Parse(request.RequestUri!.Segments[^1]);
        var response = serve(bodyId) is { } bytes
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
            : new HttpResponseMessage(HttpStatusCode.NotFound);
        ConfigureResponse?.Invoke(response);
        return Task.FromResult(response);
    }

    private sealed class FakeHostCredential : TokenCredential
    {
        public List<TokenRequestContext> Requests { get; } = [];
        public bool Fails { get; set; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(requestContext);
            if (Fails)
                throw new AuthenticationFailedException(CredentialError);
            return new AccessToken(WorkloadToken, DateTimeOffset.MaxValue);
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
