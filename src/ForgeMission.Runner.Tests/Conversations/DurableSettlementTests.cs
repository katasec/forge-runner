using Azure.Messaging.ServiceBus;
using ForgeMission.Conversations.Contracts;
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
        var settlements = new MissionRunHandlerTests.RecordingPublisher();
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
        var settlements = new MissionRunHandlerTests.RecordingPublisher();
        await using var client = new ServiceBusClient("Endpoint=sb://unused.servicebus.windows.net/;SharedAccessKeyName=unused;SharedAccessKey=dW51c2Vk");
        var consumer = new AzureServiceBusMissionCommandConsumer(
            client, new ConversationServiceBusOptions(), Profiles,
            (_, _) => new FakeExpertRunner((_, _) => new StepEnvelope("hi")), new RecordingProgressPublisher(),
            new RunSettlementReporter(settlements, NullLogger<RunSettlementReporter>.Instance),
            NullLogger<AzureServiceBusMissionCommandConsumer>.Instance);
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:definition", "definition",
            MissionHandsProfile.NoHands, GenericDurableMissionProcessorTests.Package(profile: "anthropic"));
        var start = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", "hello", [], null, Launch: launch, MemberId: Guid.NewGuid());

        WorkerSessionState? session = null;
        await ProcessAsync(consumer, start, () => session, s => session = s);

        Assert.Equal("claude-haiku-4-5-20251001", Assert.Single(settlements.Sent).Usage.Model);
    }

    private static readonly IReadOnlyDictionary<string, ProviderProfile> Profiles = new Dictionary<string, ProviderProfile>(StringComparer.Ordinal)
    {
        ["default"] = new() { Provider = "openai", Model = "test-model" },
        ["anthropic"] = new() { Provider = "anthropic", Model = "claude-haiku-4-5-20251001" },
    };

    [Fact]
    public async Task A_command_without_a_member_is_left_unsettled()
    {
        var settlements = new MissionRunHandlerTests.RecordingPublisher();

        await RunPausedThenResumedTurnAsync(member: null, settlements);

        Assert.Empty(settlements.Sent);
    }

    /// <summary>Drives a start that pauses for a hands tool and its resume through the consumer's
    /// SDK-independent core, carrying session state between them as the session queue would.</summary>
    private static async Task<(ConversationCommand Start, ConversationCommand Resume)> RunPausedThenResumedTurnAsync(
        Guid? member, MissionRunHandlerTests.RecordingPublisher settlements)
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
        var progress = new RecordingProgressPublisher();
        await using var client = new ServiceBusClient("Endpoint=sb://unused.servicebus.windows.net/;SharedAccessKeyName=unused;SharedAccessKey=dW51c2Vk");
        var consumer = new AzureServiceBusMissionCommandConsumer(
            client, new ConversationServiceBusOptions(), Profiles, (_, _) => runner, progress,
            new RunSettlementReporter(settlements, NullLogger<RunSettlementReporter>.Instance),
            NullLogger<AzureServiceBusMissionCommandConsumer>.Instance);

        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:definition", "definition",
            MissionHandsProfile.ProjectWorkspace, GenericDurableMissionProcessorTests.Package(agent: true));
        var start = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", "hello", [], null, Launch: launch, MemberId: member);

        WorkerSessionState? session = null;
        await ProcessAsync(consumer, start, () => session, s => session = s);
        var paused = Assert.Single(progress.Sent, p => p.Kind == ConversationEventKind.MissionHandsRequested);
        var request = paused.MissionHandsRequest!;

        var resume = start with
        {
            CommandId = ConversationDeterministicIds.MissionHandsContinuation(request.ToolRequestId),
            Kind = ConversationCommandKind.ContinueAfterTool,
            ToolResult = new ConversationToolResult(request.ToolRequestId, "file contents", false),
            OpaqueContinuation = paused.OpaqueContinuation,
            ProviderToolCallId = request.ProviderToolCallId,
        };
        await ProcessAsync(consumer, resume, () => session, s => session = s);

        Assert.Equal(2, calls);
        Assert.Equal(ConversationRunStatus.Completed, progress.Sent[^1].RunStatus);
        return (start, resume);
    }

    private static Task ProcessAsync(AzureServiceBusMissionCommandConsumer consumer, ConversationCommand command,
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

    private sealed class RecordingProgressPublisher : IConversationProgressPublisher
    {
        public List<ConversationProgress> Sent { get; } = [];

        public Task PublishAsync(ConversationProgress progress, string tenantId, CancellationToken ct)
        {
            Sent.Add(progress);
            return Task.CompletedTask;
        }
    }
}
