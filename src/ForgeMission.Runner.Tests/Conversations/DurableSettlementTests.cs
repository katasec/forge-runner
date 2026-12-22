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
    [Theory]
    [InlineData("default", null, 0L)]
    [InlineData("anthropic", "claude-opus-5-5", 5_000L)]
    [InlineData("default", "gpt-6-luna", 2_048L)]
    public async Task A_paused_then_resumed_turn_executes_and_settles_with_the_same_model(
        string profileName, string? pinnedModel, long cached)
    {
        var member = Guid.NewGuid();
        var settlements = new RecordingPublisher();
        var configured = Profiles[profileName];
        var selection = pinnedModel is null ? null : new MissionModelSelection(configured.Provider, pinnedModel);
        var expectedModel = pinnedModel ?? configured.Model;
        var (start, resume, boundProfiles) = await RunPausedThenResumedTurnAsync(member, settlements, selection, cached);

        Assert.Equal(2, settlements.Sent.Count);
        Assert.Equal(2, boundProfiles.Count);
        Assert.All(boundProfiles, profile =>
        {
            Assert.Equal((configured.Provider, configured.ApiKey, configured.Endpoint), (profile.Provider, profile.ApiKey, profile.Endpoint));
            Assert.Equal(expectedModel, profile.Model);
        });
        Assert.All(settlements.Sent, s =>
        {
            Assert.Equal(member, s.MemberId);
            Assert.Equal(start.RunId!.Value.ToString("N"), s.RunId);
            Assert.Equal("Durable", s.MissionRef);
            Assert.Equal(expectedModel, s.Usage.Model);
            Assert.Equal(10, s.Usage.InputTokens);
            Assert.Equal(4, s.Usage.OutputTokens);
        });
        Assert.Equal([start.CommandId.ToString("N"), resume.CommandId.ToString("N")], settlements.Sent.Select(s => s.Segment));
        Assert.Equal([cached, 0L], settlements.Sent.Select(s => s.Usage.CacheCreationInputTokens));
        Assert.Equal([0L, cached], settlements.Sent.Select(s => s.Usage.CacheReadInputTokens));
    }

    [Theory]
    [InlineData("codex-cli", "gpt-6.3-astra", false)]
    [InlineData("claude-cli", "claude-opus-5-5", false)]
    [InlineData("claude-cli", "claude-opus-5-5", true)]
    public async Task Client_inference_settles_only_segment_compute_without_a_hosted_runner(string provider, string model, bool failed)
    {
        var bus = new FakeConversationBus();
        var settlements = new RecordingPublisher();
        var consumer = Consumer(bus, Reader(bus), settlements,
            (_, _) => throw new InvalidOperationException("A client model must not create a hosted runner."));
        var package = GenericDurableMissionProcessorTests.Package(profile: "review", selection: new(provider, model));
        var start = bus.Start(GenericDurableMissionProcessorTests.Launch(package), member: Guid.NewGuid());
        WorkerSessionState? session = null;
        Assert.Equal(CommandDisposition.Complete, await ProcessAsync(consumer, start, () => session, s => session = s));
        var paused = Assert.Single(bus.Facts, p => p.Kind == ConversationEventKind.MissionHandsRequested);
        Assert.Equal(PipelineToolCall.ClientInference, paused.MissionHandsRequest!.ToolName);
        Assert.Equal(WorkerSessionPhase.WaitingForHands, session!.Phase);
        Assert.Single(settlements.Sent);

        var resume = bus.Resume(start, paused, failed ? "private diagnostics" : "client answer", failed);
        Assert.Equal(CommandDisposition.Complete, await ProcessAsync(consumer, resume, () => session, s => session = s));

        Assert.Equal(failed ? ConversationRunStatus.Failed : ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
        Assert.Equal([start.CommandId.ToString("N"), resume.CommandId.ToString("N")], settlements.Sent.Select(s => s.Segment));
        Assert.All(settlements.Sent, segment =>
        {
            Assert.Equal(start.RunId!.Value.ToString("N"), segment.RunId);
            Assert.True(segment.Usage.ComputeSeconds > 0);
            Assert.Null(segment.Usage.Model);
            Assert.Equal(0, segment.Usage.InputTokens);
            Assert.Equal(0, segment.Usage.OutputTokens);
            Assert.Equal(0, segment.Usage.CacheCreationInputTokens);
            Assert.Equal(0, segment.Usage.CacheReadInputTokens);
        });
        if (failed)
            Assert.DoesNotContain("private diagnostics", bus.Text(Assert.Single(bus.Facts, f => f.Kind == ConversationEventKind.Error).Reason));
        else
            Assert.Equal("client answer", bus.Text(bus.Facts[^2].Text));
    }

    [Theory]
    [InlineData("mismatched pair", "not supported")]
    [InlineData("mixed profiles", "exactly one reachable")]
    [InlineData("unconfigured alias", "not configured")]
    [InlineData("unconfigured provider", "not configured")]
    public async Task Invalid_selection_or_unconfigured_profile_fails_before_building_a_runner(string fault, string expectedReason)
    {
        var selection = fault switch
        {
            "mismatched pair" => new MissionModelSelection("openai", "claude-opus-5-5"),
            "unconfigured alias" => null,
            _ => new MissionModelSelection("anthropic", "claude-opus-5-5"),
        };
        var profiles = fault == "unconfigured provider"
            ? new Dictionary<string, ProviderProfile> { ["default"] = Profiles["default"] }
            : Profiles;
        var settlements = new RecordingPublisher();
        var bus = new FakeConversationBus();
        var consumer = Consumer(bus, Reader(bus), settlements,
            (_, _) => throw new InvalidOperationException("An invalid package must not build a runner."), profiles);
        var package = GenericDurableMissionProcessorTests.Package(profile: "review", followUp: fault == "mixed profiles", selection: selection);
        var start = bus.Start(GenericDurableMissionProcessorTests.Launch(package), member: Guid.NewGuid());

        var disposition = await ProcessAsync(consumer, start, () => null, _ => { });

        Assert.Equal(CommandDisposition.Complete, disposition);
        Assert.Equal(ConversationRunStatus.Failed, bus.Facts[^1].RunStatus);
        var error = Assert.Single(bus.Facts, fact => fact.Kind == ConversationEventKind.Error);
        Assert.Contains(expectedReason, bus.Text(error.Reason));
        var usage = Assert.Single(settlements.Sent).Usage;
        Assert.Equal(0, usage.InputTokens);
        Assert.Equal(0, usage.OutputTokens);
        Assert.Null(usage.Model);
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
        ["default"] = new() { Provider = "openai", Model = "test-model", ApiKey = "openai-key", Endpoint = "https://openai.test" },
        ["anthropic"] = new() { Provider = "anthropic", Model = "claude-haiku-4-5-20251001", ApiKey = "server-key", Endpoint = "https://provider.test" },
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
    private static async Task<(ConversationCommand Start, ConversationCommand Resume, List<ProviderProfile> BoundProfiles)> RunPausedThenResumedTurnAsync(
        Guid? member, RecordingPublisher settlements, MissionModelSelection? selection, long cached)
    {
        var calls = 0;
        var boundProfiles = new List<ProviderProfile>();
        var bus = new FakeConversationBus();
        var consumer = Consumer(bus, Reader(bus), settlements, (profile, usage) =>
        {
            boundProfiles.Add(profile);
            return new FakeExpertRunner((_, context) =>
            {
                var details = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 4 };
                if (cached > 0)
                {
                    var key = calls == 0 ? nameof(UsageAccumulator.CacheCreationInputTokens) : nameof(UsageAccumulator.CacheReadInputTokens);
                    details.AdditionalCounts = new() { [key] = cached };
                }
                usage.Add(details);
                if (calls++ != 0) return new StepEnvelope("resumed answer");
                context["tool_calls"] = (IReadOnlyList<FunctionCallContent>)[new FunctionCallContent("provider-call", "Read",
                    new Dictionary<string, object?> { ["file_path"] = "notes.txt" })];
                return new StepEnvelope("requesting read");
            });
        });
        var package = GenericDurableMissionProcessorTests.Package(agent: true, profile: selection is null ? null : "review", selection: selection);
        var start = bus.Start(GenericDurableMissionProcessorTests.Launch(package, MissionHandsProfile.ProjectWorkspace), member: member);

        WorkerSessionState? session = null;
        Assert.Equal(CommandDisposition.Complete, await ProcessAsync(consumer, start, () => session, s => session = s));
        var paused = Assert.Single(bus.Facts, p => p.Kind == ConversationEventKind.MissionHandsRequested);

        var resume = bus.Resume(start, paused, "file contents");
        Assert.Equal(CommandDisposition.Complete, await ProcessAsync(consumer, resume, () => session, s => session = s));

        Assert.Equal(2, calls);
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
        return (start, resume, boundProfiles);
    }

    internal static AzureServiceBusMissionCommandConsumer Consumer(FakeConversationBus bus, ConversationHostBodyReader reader,
        RecordingPublisher settlements, Func<ProviderProfile, UsageAccumulator, IExpertRunner> buildRunner,
        IReadOnlyDictionary<string, ProviderProfile>? profiles = null) =>
        new(new ServiceBusClient("Endpoint=sb://unused.servicebus.windows.net/;SharedAccessKeyName=unused;SharedAccessKey=dW51c2Vk"),
            new ConversationServiceBusOptions(), profiles ?? Profiles, buildRunner, bus, reader,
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
