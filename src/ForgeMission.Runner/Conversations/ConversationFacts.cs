using System.Text;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.Runner.Conversations;

/// <summary>A progress fact ready to send, with the bodies its references name (Phase 54 Task 8).
/// The bodies go out as chunk messages before the fact, in the same session.</summary>
internal sealed record OutgoingFact(ConversationProgress Fact, IReadOnlyList<ConversationBody> Bodies,
    IReadOnlyList<MissionContentChunkEnvelope>? ContentChunks = null);

/// <summary>A body the runner produced is larger than <see cref="ConversationBodyLimits.MaxBodyBytes"/>.
/// Its message is short and fixed, so it can itself be an Error reason.</summary>
internal sealed class ConversationBodyTooLargeException(string field, int bytes)
    : Exception($"The {field} body is {bytes} bytes; the limit is {ConversationBodyLimits.MaxBodyBytes} bytes.");

/// <summary>
/// The one place the runner builds progress facts (Phase 54 Task 8, B5/B6). Every text field is a
/// body owned by the fact's final <c>EventId</c> — the Host derives the expected body id from it —
/// and every body is checked against the 4 MiB cap here. An over-cap body throws
/// <see cref="ConversationBodyTooLargeException"/>, except an Error reason, which is replaced by a
/// fixed short reason so a failure can always be recorded. Live deltas carry inline text only.
/// </summary>
internal static class ConversationFacts
{
    public const string ReasonTooLarge = "The failure reason exceeded the 4 MiB body limit.";

    public static OutgoingFact Started(ConversationCommand command, Guid eventId, int? attempt, string text)
    {
        var body = Body(eventId, ConversationBodyFields.Text, text);
        return new(Progress(command, eventId, ConversationEventKind.ParticipantStarted, attempt) with { Text = body.Reference }, [body]);
    }

    public static OutgoingFact Message(ConversationCommand command, Guid eventId, int? attempt, string text)
    {
        var body = Body(eventId, ConversationBodyFields.Text, text);
        return new(Progress(command, eventId, ConversationEventKind.ParticipantMessage, attempt) with { Text = body.Reference }, [body]);
    }

    public static OutgoingFact Error(ConversationCommand command, Guid eventId, int? attempt, string reason)
    {
        var fits = Encoding.UTF8.GetByteCount(reason) <= ConversationBodyLimits.MaxBodyBytes;
        var body = Body(eventId, ConversationBodyFields.Reason, fits ? reason : ReasonTooLarge);
        return new(Progress(command, eventId, ConversationEventKind.Error, attempt) with { Reason = body.Reference }, [body]);
    }

    public static OutgoingFact RunStatus(ConversationCommand command, Guid eventId, ConversationRunStatus status) =>
        new(Progress(command, eventId, ConversationEventKind.RunStatus, attempt: null) with { RunStatus = status }, []);

    public static OutgoingFact Artifact(ConversationCommand command, Guid eventId, int attempt,
        ConversationArtifactReference artifact, byte[] bytes)
    {
        var content = artifact.Content!;
        var body = new ConversationBody(new(content.ContentId, bytes.Length, content.Sha256), bytes);
        var slot = "output/" + artifact.RelativePath!["outputs/".Length..];
        var chunks = ConversationBodies.Chunks(body).Select(chunk => new MissionContentChunkEnvelope(command.ConversationId,
            command.RunId!.Value, slot, content, chunk.Index, chunk.Count, chunk.Bytes)).ToArray();
        return new(Progress(command, eventId, ConversationEventKind.Artifact, attempt) with { Artifact = artifact }, [], chunks);
    }

    /// <summary>The hands request fact: its arguments and the saved continuation are both bodies of
    /// the request's own id, which is also the fact's event id.</summary>
    public static OutgoingFact HandsRequest(ConversationCommand command, Guid requestId, int? attempt, string missionLocation,
        string agentLocation, string providerToolCallId, string toolName, string argumentsJson, string continuation)
    {
        var arguments = Body(requestId, ConversationBodyFields.Arguments, argumentsJson);
        var saved = Body(requestId, ConversationBodyFields.Continuation, continuation);
        var request = new MissionToolRequestWire(requestId, command.ConversationId, command.CommandId, missionLocation,
            agentLocation, providerToolCallId, toolName, arguments.Reference);
        var fact = Progress(command, requestId, ConversationEventKind.MissionHandsRequested, attempt)
            with { MissionHandsRequest = request, OpaqueContinuation = saved.Reference };
        return new(fact, [arguments, saved]);
    }

    /// <summary>A live-only delta: a fresh event id and inline text, never a body.</summary>
    public static ConversationProgress Delta(ConversationCommand command, int attempt, string text) =>
        Progress(command, Guid.NewGuid(), ConversationEventKind.ParticipantDelta, attempt) with { DeltaText = text };

    /// <summary>The body of <paramref name="field"/> owned by <paramref name="ownerId"/>, within the cap.</summary>
    public static ConversationBody Body(Guid ownerId, string field, string text)
    {
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > ConversationBodyLimits.MaxBodyBytes)
            throw new ConversationBodyTooLargeException(field, bytes);
        return ConversationBodies.Create(ownerId, field, text);
    }

    private static ConversationProgress Progress(ConversationCommand command, Guid eventId, ConversationEventKind kind, int? attempt) =>
        new(eventId, command.ConversationId, command.RunId, kind, ConversationParticipant.Forge, attempt,
            null, null, null, null, null, null, null, DateTimeOffset.UtcNow);
}
