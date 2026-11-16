using Azure.Messaging.ServiceBus;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Adapters;
using ForgeMission.Core.Manifest;
using ForgeMission.Core.Runtime;
using ForgeMission.Runner.Conversations;
using ForgeMission.Runner.Settlement;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeMission.Runner.Tests.Conversations;

/// <summary>
/// Phase 52.1 Task 5: the durable queue entry point settles every run segment to the member the
/// Host stamped on the command. A paused-then-resumed turn is two commands of one run, so it
/// settles twice with the same run id and distinct segments; a historic command with no member
/// settles nothing.
/// </summary>
public sealed class DurableSettlementTests
{
    [Fact]
    public async Task A_paused_then_resumed_turn_settles_each_segment_to_the_commands_member()
    {
        var member = Guid.NewGuid();
        var settlements = new RecordingPublisher();
        var (start, resume) = await RunPausedThenResumedTurnAsync(member, settlements);

        Assert.Equal(2, settlements.Sent.Count);
        Assert.All(settlements.Sent, s =>
        {
            Assert.Equal(member, s.MemberId);
            Assert.Equal(start.RunId!.Value.ToString("N"), s.RunId);
            Assert.Equal("Durable", s.MissionRef);
            Assert.Equal("test-model", s.Usage.Model);
        });
        Assert.Equal([start.CommandId.ToString("N"), resume.CommandId.ToString("N")], settlements.Sent.Select(s => s.Segment));
    }

    [Fact]
    public async Task A_package_using_anthropic_settles_at_the_anthropic_profile_model()
    {
        var settlements = new RecordingPublisher();
        var bus = new FakeConversationBus();
        await using var client = new ServiceBusClient("Endpoint=sb://unused.servicebus.windows.net/;SharedAccessKeyName=unused;SharedAccessKey=dW51c2Vk");
        var consumer = new AzureServiceBusMissionCommandConsumer(
            client, new ConversationServiceBusOptions(), Profiles,
            (_, _) => new FakeExpertRunner((_, _) => new StepEnvelope("hi")), bus, Reader(bus),
            new RunSettlementReporter(settlements, NullLogger<RunSettlementReporter>.Instance),
            NullLogger<AzureServiceBusMissionCommandConsumer>.Instance);
        var start = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package(profile: "anthropic")),
            member: Guid.NewGuid());

        WorkerSessionState? session = null;
        await ProcessAsync(consumer, start, () => session, s => session = s);

        Assert.Equal("claude-haiku-4-5-20251001", Assert.Single(settlements.Sent).Usage.Model);
    }

    [Fact]
    public async Task A_failed_settlement_send_is_logged_and_the_command_still_completes()
    {
        var settlements = new RecordingPublisher { Fail = true };
        var bus = new FakeConversationBus();
        var consumer = Consumer(bus, Reader(bus), settlements, (_, _) => new FakeExpertRunner((_, _) => new StepEnvelope("hi")));
        var start = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package()),
            member: Guid.NewGuid());

        WorkerSessionState? session = null;
        var disposition = await ProcessAsync(consumer, start, () => session, s => session = s);

        Assert.Equal(CommandDisposition.Complete, disposition);
        Assert.Equal(1, settlements.Attempts);
        Assert.Empty(settlements.Sent);
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
    }

    private static readonly IReadOnlyDictionary<string, ProviderProfile> Profiles = new Dictionary<string, ProviderProfile>(StringComparer.Ordinal)
    {
        ["default"] = new() { Provider = "openai", Model = "test-model" },
        ["anthropic"] = new() { Provider = "anthropic", Model = "claude-haiku-4-5-20251001" },
    };

    [Fact]
    public async Task A_command_without_a_member_is_abandoned_unsettled_because_its_bodies_cannot_be_read()
    {
        var settlements = new RecordingPublisher();
        var bus = new FakeConversationBus();
        var consumer = Consumer(bus, Reader(bus), settlements, (_, _) => new ThrowingExpertRunner());
        var start = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package()), member: null);

        var disposition = await ProcessAsync(consumer, start, () => null, _ => throw new InvalidOperationException("No save expected."));

        Assert.Equal(CommandDisposition.Abandon, disposition);
        Assert.Empty(settlements.Sent);
        Assert.Empty(bus.Sent);
    }

    /// <summary>Drives a start that pauses for a hands tool and its resume through the consumer's
    /// SDK-independent core, carrying session state between them as the session queue would.</summary>
    private static async Task<(ConversationCommand Start, ConversationCommand Resume)> RunPausedThenResumedTurnAsync(
        Guid? member, RecordingPublisher settlements)
    {
        var calls = 0;
        var runner = new FakeExpertRunner((_, context) =>
        {
            if (calls++ == 0)
            {
                context["tool_calls"] = (IReadOnlyList<FunctionCallContent>)[new FunctionCallContent("provider-call", "Read",
                    new Dictionary<string, object?> { ["file_path"] = "notes.txt" })];
                return new StepEnvelope("requesting read");
            }
            return new StepEnvelope("resumed answer");
        });
        var bus = new FakeConversationBus();
        var consumer = Consumer(bus, Reader(bus), settlements, (_, _) => runner);
        var start = bus.Start(GenericDurableMissionProcessorTests.Launch(GenericDurableMissionProcessorTests.Package(agent: true),
            MissionHandsProfile.ProjectWorkspace), member: member);

        WorkerSessionState? session = null;
        Assert.Equal(CommandDisposition.Complete, await ProcessAsync(consumer, start, () => session, s => session = s));
        var paused = Assert.Single(bus.Facts, p => p.Kind == ConversationEventKind.MissionHandsRequested);

        var resume = bus.Resume(start, paused, "file contents");
        Assert.Equal(CommandDisposition.Complete, await ProcessAsync(consumer, resume, () => session, s => session = s));

        Assert.Equal(2, calls);
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
        return (start, resume);
    }

    internal static AzureServiceBusMissionCommandConsumer Consumer(FakeConversationBus bus, ConversationHostBodyReader reader,
        RecordingPublisher settlements, Func<ProviderProfile, UsageAccumulator, IExpertRunner> buildRunner) =>
        new(new ServiceBusClient("Endpoint=sb://unused.servicebus.windows.net/;SharedAccessKeyName=unused;SharedAccessKey=dW51c2Vk"),
            new ConversationServiceBusOptions(), Profiles, buildRunner, bus, reader,
            new RunSettlementReporter(settlements, NullLogger<RunSettlementReporter>.Instance),
            NullLogger<AzureServiceBusMissionCommandConsumer>.Instance);

    /// <summary>A real body reader over a stand-in Host route that serves the bus's bodies.</summary>
    internal static ConversationHostBodyReader Reader(FakeConversationBus bus) =>
        HostBodyRouteHandler.Reader(new HostBodyRouteHandler(bus.Serve));

    internal static Task<CommandDisposition> ProcessAsync(AzureServiceBusMissionCommandConsumer consumer, ConversationCommand command,
        Func<WorkerSessionState?> load, Action<WorkerSessionState> save)
    {
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromObjectAsJson(command, ConversationContractsJsonContext.Default.Options),
            messageId: command.CommandId.ToString("N"),
            sessionId: command.ConversationId.ToString("N"),
            properties: new Dictionary<string, object> { ["tenant_id"] = "tenant" });
        return consumer.ProcessCommandCoreAsync(
            message,
            loadSessionAsync: _ => Task.FromResult(load()),
            saveSessionAsync: (state, _) => { save(state); return Task.CompletedTask; },
            CancellationToken.None);
    }
}
