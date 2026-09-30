using System.Net;
using System.Text;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using ForgeMission.Runner.Conversations;

namespace ForgeMission.Runner.Tests.Conversations;

/// <summary>Phase 54 Task 8b (B10): a command's bodies are read from the Host's internal body route
/// as the command's member; the bytes must match the reference; any read failure abandons the
/// command before anything is saved, published, or settled.</summary>
public sealed class ConversationHostBodyReaderTests
{
    private const string Text = "héllo body";

    [Fact]
    public async Task Reads_a_body_through_the_host_route_as_the_member()
    {
        var conversationId = Guid.NewGuid();
        var member = Guid.NewGuid();
        var body = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Goal, Text);
        var handler = new HostBodyRouteHandler(id => id == body.Reference.BodyId ? body.Utf8.ToArray() : null);

        var text = await HostBodyRouteHandler.Reader(handler).ReadAsync(conversationId, member, body.Reference, CancellationToken.None);

        Assert.Equal(Text, text);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(ConversationBodies.Route(conversationId, body.Reference.BodyId), request.RequestUri!.AbsolutePath);
        Assert.Equal(member, Guid.Parse(Assert.Single(request.Headers.GetValues(ConversationMemberHeader.Name))));
    }

    [Fact]
    public async Task A_command_without_a_member_fails_without_a_request()
    {
        var handler = new HostBodyRouteHandler(_ => throw new InvalidOperationException("No request expected."));
        var body = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Goal, Text);

        var failure = await Assert.ThrowsAsync<ConversationBodyReadException>(() =>
            HostBodyRouteHandler.Reader(handler).ReadAsync(Guid.NewGuid(), null, body.Reference, CancellationToken.None));

        Assert.Equal(ConversationBodyReadFailure.NoMember, failure.Failure);
        Assert.Empty(handler.Requests);
    }

    public static TheoryData<string, ConversationBodyReadFailure> Failures => new()
    {
        { "not-found", ConversationBodyReadFailure.Status },
        { "server-error", ConversationBodyReadFailure.Status },
        { "short", ConversationBodyReadFailure.SizeMismatch },
        { "tampered", ConversationBodyReadFailure.HashMismatch },
        { "transport", ConversationBodyReadFailure.Transport },
        { "timeout", ConversationBodyReadFailure.Timeout },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Every_read_failure_is_a_typed_body_read_exception(string fault, ConversationBodyReadFailure expected)
    {
        var body = ConversationBodies.Create(Guid.NewGuid(), ConversationBodyFields.Goal, Text);
        var handler = new HostBodyRouteHandler(_ => fault switch
        {
            "short" => body.Utf8[..^1].ToArray(),
            "tampered" => Encoding.UTF8.GetBytes(Text.ToUpperInvariant()),
            "not-found" => null,
            _ => body.Utf8.ToArray(),
        })
        {
            Status = fault == "server-error" ? HttpStatusCode.InternalServerError : null,
            Throw = fault switch
            {
                "transport" => new HttpRequestException("Connection refused."),
                "timeout" => new TaskCanceledException("The request timed out."),
                _ => null,
            },
        };

        var failure = await Assert.ThrowsAsync<ConversationBodyReadException>(() =>
            HostBodyRouteHandler.Reader(handler).ReadAsync(Guid.NewGuid(), Guid.NewGuid(), body.Reference, CancellationToken.None));

        Assert.Equal(expected, failure.Failure);
    }

    [Fact]
    public async Task A_start_whose_body_read_fails_is_abandoned_with_nothing_saved_published_or_settled()
    {
        var bus = new FakeConversationBus();
        var settlements = new MissionRunHandlerTests.RecordingPublisher();
        var reader = HostBodyRouteHandler.Reader(new HostBodyRouteHandler(_ => null));
        var consumer = DurableSettlementTests.Consumer(bus, reader, settlements, (_, _) => new ThrowingExpertRunner());
        var start = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package()), member: Guid.NewGuid());

        var disposition = await DurableSettlementTests.ProcessAsync(consumer, start, () => null,
            _ => throw new InvalidOperationException("No save expected."));

        Assert.Equal(CommandDisposition.Abandon, disposition);
        Assert.Empty(bus.Sent);
        Assert.Empty(settlements.Sent);
    }

    [Fact]
    public async Task A_resume_whose_body_read_fails_is_abandoned_and_leaves_the_waiting_session_untouched()
    {
        var bus = new FakeConversationBus();
        var settlements = new MissionRunHandlerTests.RecordingPublisher();
        var start = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package(agent: true),
            MissionHandsProfile.ProjectWorkspace), member: Guid.NewGuid());
        WorkerSessionState? session = null;
        var healthy = DurableSettlementTests.Consumer(bus, DurableSettlementTests.Reader(bus), settlements,
            (_, _) => GenericDurableMissionProcessorTests.RequestingReadRunner());
        await DurableSettlementTests.ProcessAsync(healthy, start, () => session, s => session = s);
        var resume = bus.Resume(start, bus.Facts.Single(f => f.Kind == ConversationEventKind.MissionHandsRequested), "file contents");
        var waiting = session;
        var sentBefore = bus.Sent.Count;
        var failing = DurableSettlementTests.Consumer(bus,
            HostBodyRouteHandler.Reader(new HostBodyRouteHandler(_ => null) { Status = HttpStatusCode.ServiceUnavailable }),
            settlements, (_, _) => new ThrowingExpertRunner());

        var disposition = await DurableSettlementTests.ProcessAsync(failing, resume, () => session, s => session = s);

        Assert.Equal(CommandDisposition.Abandon, disposition);
        Assert.Same(waiting, session);
        Assert.Equal(WorkerSessionPhase.WaitingForHands, session!.Phase);
        Assert.Equal(sentBefore, bus.Sent.Count);
        Assert.Single(settlements.Sent);
    }
}
