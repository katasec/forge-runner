using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeMission.Runner.Conversations;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using Microsoft.Extensions.AI;

namespace ForgeMission.Runner.Tests.Conversations;

public sealed class GenericDurableMissionProcessorTests
{
    [Fact]
    public async Task Authored_package_runs_without_worker_catalog_or_image_content()
    {
        var package = Package();
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:definition", "definition", MissionHandsProfile.NoHands, package);
        var command = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", "hello", [], null, Launch: launch);
        var published = new List<ConversationProgress>();
        var processor = new MissionCommandProcessor(new FakeExpertRunner((_, context) =>
            new StepEnvelope($"answer:{context["task"]}")));

        var state = await processor.ProcessAsync(command, "dev", null,
            (_, _) => Task.CompletedTask,
            (progress, _, _) => { published.Add(progress); return Task.CompletedTask; }, CancellationToken.None);

        Assert.Equal(WorkerSessionPhase.Terminal, state.Phase);
        Assert.Contains(published, progress => progress.Kind == ConversationEventKind.ParticipantMessage && progress.Text == "answer:hello");
        Assert.Equal(ConversationRunStatus.Completed, published[^1].RunStatus);
    }

    [Fact]
    public async Task Composed_mission_input_is_the_root_input_and_goal_is_the_fallback()
    {
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:definition", "definition", MissionHandsProfile.NoHands, Package());
        var command = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", "what is my name?", [], null, Launch: launch,
            MissionInput: "user: my name is Ameer\n\nassistant: Hi Ameer\n\nuser: what is my name?");
        var published = new List<ConversationProgress>();
        var processor = new MissionCommandProcessor(new FakeExpertRunner((_, context) =>
            new StepEnvelope($"answer:{context["task"]}")));

        await processor.ProcessAsync(command, "dev", null,
            (_, _) => Task.CompletedTask,
            (progress, _, _) => { published.Add(progress); return Task.CompletedTask; }, CancellationToken.None);

        Assert.Contains(published, progress => progress.Kind == ConversationEventKind.ParticipantMessage &&
            progress.Text == $"answer:{command.MissionInput}");
        Assert.Equal(ConversationRunStatus.Completed, published[^1].RunStatus);
    }

    [Fact]
    public async Task A_step_using_anthropic_runs_on_the_anthropic_profile()
    {
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:definition", "definition", MissionHandsProfile.NoHands, Package(profile: "anthropic"));
        var command = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", "hello", [], null, Launch: launch);
        var published = new List<ConversationProgress>();
        var processor = new MissionCommandProcessor(new Dictionary<string, IExpertRunner>(StringComparer.Ordinal)
        {
            ["default"] = new ThrowingExpertRunner(),
            ["anthropic"] = new FakeExpertRunner((_, context) => new StepEnvelope($"claude:{context["task"]}")),
        });

        await processor.ProcessAsync(command, "dev", null, (_, _) => Task.CompletedTask,
            (progress, _, _) => { published.Add(progress); return Task.CompletedTask; }, CancellationToken.None);

        Assert.Contains(published, progress => progress.Kind == ConversationEventKind.ParticipantMessage && progress.Text == "claude:hello");
        Assert.Equal(ConversationRunStatus.Completed, published[^1].RunStatus);
    }

    [Fact]
    public async Task A_step_using_an_unlisted_profile_is_rejected_before_runner_access()
    {
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:definition", "definition", MissionHandsProfile.NoHands, Package(profile: "forbidden"));
        var command = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", "hello", [], null, Launch: launch);
        var published = new List<ConversationProgress>();
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner());

        await processor.ProcessAsync(command, "dev", null, (_, _) => Task.CompletedTask,
            (progress, _, _) => { published.Add(progress); return Task.CompletedTask; }, CancellationToken.None);

        var error = Assert.Single(published, progress => progress.Kind == ConversationEventKind.Error);
        Assert.Contains("'forbidden'", error.Reason, StringComparison.Ordinal);
        Assert.Equal(ConversationRunStatus.Failed, published[^1].RunStatus);
    }

    [Fact]
    public async Task Tampered_package_is_rejected_before_runner_access()
    {
        var package = Package() with { PackageHash = "sha256:tampered" };
        var command = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", "hello", [], null, Launch: new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:definition", "definition", MissionHandsProfile.NoHands, package));
        var published = new List<ConversationProgress>();
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner());

        await processor.ProcessAsync(command, "dev", null, (_, _) => Task.CompletedTask,
            (progress, _, _) => { published.Add(progress); return Task.CompletedTask; }, CancellationToken.None);

        Assert.Contains(published, progress => progress.Kind == ConversationEventKind.Error);
        Assert.Equal(ConversationRunStatus.Failed, published[^1].RunStatus);
    }

    [Fact]
    public async Task Root_tool_pause_becomes_an_opaque_hands_request_without_provider_transcript()
    {
        var package = Package(agent: true);
        var command = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", "hello", [], null, Launch: new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:definition", "definition",
                MissionHandsProfile.ProjectWorkspace, package));
        var published = new List<ConversationProgress>();
        var processor = new MissionCommandProcessor(new FakeExpertRunner((_, context) =>
        {
            context["tool_calls"] = (IReadOnlyList<FunctionCallContent>)[new FunctionCallContent("provider-call", "Read",
                new Dictionary<string, object?> { ["file_path"] = "notes.txt" })];
            return new StepEnvelope("requesting read");
        }));

        var state = await processor.ProcessAsync(command, "dev", null, (_, _) => Task.CompletedTask,
            (progress, _, _) => { published.Add(progress); return Task.CompletedTask; }, CancellationToken.None);

        var request = Assert.Single(published, progress => progress.Kind == ConversationEventKind.MissionHandsRequested);
        Assert.Equal(WorkerSessionPhase.WaitingForHands, state.Phase);
        Assert.NotNull(request.MissionHandsRequest);
        Assert.Equal("provider-call", request.MissionHandsRequest!.ProviderToolCallId);
        Assert.False(string.IsNullOrWhiteSpace(request.OpaqueContinuation));
        Assert.DoesNotContain("providerMessages", request.OpaqueContinuation, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("originalMessages", request.OpaqueContinuation, StringComparison.OrdinalIgnoreCase);
        // The client-facing request carries no continuation; only the internal progress fact does.
        var requestJson = JsonSerializer.Serialize(request.MissionHandsRequest, ConversationContractsJsonContext.Default.MissionToolRequest);
        Assert.DoesNotContain(request.OpaqueContinuation!, requestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("continuation", requestJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Exact_hands_result_resumes_the_generic_worker_once()
    {
        var package = Package(agent: true);
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:definition", "definition",
            MissionHandsProfile.ProjectWorkspace, package);
        var start = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", "hello", [], null, Launch: launch);
        var calls = 0;
        var processor = new MissionCommandProcessor(new FakeExpertRunner((_, context) =>
        {
            if (calls++ == 0)
            {
                context["tool_calls"] = (IReadOnlyList<FunctionCallContent>)[new FunctionCallContent("provider-call", "Read",
                    new Dictionary<string, object?> { ["file_path"] = "notes.txt" })];
                return new StepEnvelope("requesting read");
            }
            return new StepEnvelope("resumed answer");
        }));
        var initialProgress = new List<ConversationProgress>();
        var waiting = await processor.ProcessAsync(start, "dev", null, (_, _) => Task.CompletedTask,
            (progress, _, _) => { initialProgress.Add(progress); return Task.CompletedTask; }, CancellationToken.None);
        var paused = Assert.Single(initialProgress, progress => progress.Kind == ConversationEventKind.MissionHandsRequested);
        var request = paused.MissionHandsRequest!;
        var resume = start with
        {
            CommandId = ConversationDeterministicIds.MissionHandsContinuation(request.ToolRequestId),
            Kind = ConversationCommandKind.ContinueAfterTool,
            ToolResult = new ConversationToolResult(request.ToolRequestId, "file contents", false),
            OpaqueContinuation = paused.OpaqueContinuation,
            ProviderToolCallId = request.ProviderToolCallId,
        };
        var resumedProgress = new List<ConversationProgress>();

        var terminal = await processor.ProcessAsync(resume, "dev", waiting, (_, _) => Task.CompletedTask,
            (progress, _, _) => { resumedProgress.Add(progress); return Task.CompletedTask; }, CancellationToken.None);

        Assert.Equal(WorkerSessionPhase.Terminal, terminal.Phase);
        Assert.Equal(2, calls);
        Assert.Contains(resumedProgress, progress => progress.Text == "resumed answer");
        Assert.Equal(ConversationRunStatus.Completed, resumedProgress[^1].RunStatus);
    }

    [Fact]
    public async Task Redelivery_after_provider_boundary_is_interrupted_without_runner_replay()
    {
        var command = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", "hello", [], null, Launch: new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:definition", "definition", MissionHandsProfile.NoHands, Package()));
        var published = new List<ConversationProgress>();
        var state = new WorkerSessionState(command.CommandId, command.RunId, WorkerSessionPhase.ExecutingProvider, 0, null, Package().PackageHash);
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner());

        var final = await processor.ProcessAsync(command, "dev", state, (_, _) => Task.CompletedTask,
            (progress, _, _) => { published.Add(progress); return Task.CompletedTask; }, CancellationToken.None);

        Assert.Equal(WorkerSessionPhase.Terminal, final.Phase);
        Assert.Equal(ConversationRunStatus.Interrupted, Assert.Single(published).RunStatus);
    }

    [Fact]
    public async Task Pause_records_the_engine_version_and_package_it_was_saved_under()
    {
        var (_, waiting, _) = await PauseAsync("engine-a");

        Assert.Equal("engine-a", waiting.EngineVersion);
        Assert.Equal(Package(agent: true).PackageHash, waiting.PackageHash);
    }

    [Fact]
    public async Task Resume_on_a_different_engine_build_fails_explicitly_without_running_the_mission()
    {
        var (resume, waiting, _) = await PauseAsync("engine-a");
        var published = new List<ConversationProgress>();
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner(), engineVersion: "engine-b");

        var final = await processor.ProcessAsync(resume, "dev", waiting, (_, _) => Task.CompletedTask,
            (progress, _, _) => { published.Add(progress); return Task.CompletedTask; }, CancellationToken.None);

        AssertExplicitFailure(final, published, "paused under engine engine-a, resumed on engine-b");
    }

    [Fact]
    public async Task Resume_with_a_changed_mission_package_fails_explicitly_without_running_the_mission()
    {
        var (resume, waiting, _) = await PauseAsync("engine-a");
        var changed = Package(agent: true, prompt: "{{task}} changed");
        var mismatched = resume with { Launch = resume.Launch! with { Package = changed } };
        var published = new List<ConversationProgress>();
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner(), engineVersion: "engine-a");

        var final = await processor.ProcessAsync(mismatched, "dev", waiting, (_, _) => Task.CompletedTask,
            (progress, _, _) => { published.Add(progress); return Task.CompletedTask; }, CancellationToken.None);

        AssertExplicitFailure(final, published, $"resumed with {changed.PackageHash}");
    }

    [Fact]
    public async Task Resume_with_a_corrupt_continuation_fails_explicitly_with_Cores_reason()
    {
        var (resume, waiting, _) = await PauseAsync("engine-a");
        var corrupt = resume with { OpaqueContinuation = "{\"not\":\"a checkpoint\"}" };
        var published = new List<ConversationProgress>();
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner(), engineVersion: "engine-a");

        var final = await processor.ProcessAsync(corrupt, "dev", waiting, (_, _) => Task.CompletedTask,
            (progress, _, _) => { published.Add(progress); return Task.CompletedTask; }, CancellationToken.None);

        AssertExplicitFailure(final, published, "Continuation rejected (InvalidContinuation)");
    }

    [Theory]
    [InlineData("no-session")]
    [InlineData("not-waiting")]
    [InlineData("other-run")]
    [InlineData("missing-continuation")]
    [InlineData("missing-tool-result")]
    [InlineData("missing-call-id")]
    [InlineData("missing-package")]
    public async Task Every_unusable_resume_fails_explicitly_instead_of_ending_silently(string guard)
    {
        var (resume, waiting, _) = await PauseAsync("engine-a");
        WorkerSessionState? session = guard switch
        {
            "no-session" => null,
            "not-waiting" => waiting with { Phase = WorkerSessionPhase.Terminal },
            "other-run" => waiting with { RunId = Guid.NewGuid() },
            _ => waiting,
        };
        var command = guard switch
        {
            "missing-continuation" => resume with { OpaqueContinuation = null },
            "missing-tool-result" => resume with { ToolResult = null },
            "missing-call-id" => resume with { ProviderToolCallId = " " },
            "missing-package" => resume with { Launch = resume.Launch! with { Package = null } },
            _ => resume,
        };
        var published = new List<ConversationProgress>();
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner(), engineVersion: "engine-a");

        var final = await processor.ProcessAsync(command, "dev", session, (_, _) => Task.CompletedTask,
            (progress, _, _) => { published.Add(progress); return Task.CompletedTask; }, CancellationToken.None);

        AssertExplicitFailure(final, published, "Continuation rejected");
    }

    // Starts an agent mission on the given engine build and returns the matching resume command,
    // the saved waiting session, and the hands request the runner published.
    private static async Task<(ConversationCommand Resume, WorkerSessionState Waiting, MissionToolRequest Request)> PauseAsync(
        string engineVersion)
    {
        var launch = new DurableMissionLaunch(Guid.NewGuid(), 1, "sha256:definition", "definition",
            MissionHandsProfile.ProjectWorkspace, Package(agent: true));
        var start = new ConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConversationCommandKind.StartMission,
            "Durable", "hello", [], null, Launch: launch);
        var processor = new MissionCommandProcessor(new FakeExpertRunner((_, context) =>
        {
            context["tool_calls"] = (IReadOnlyList<FunctionCallContent>)[new FunctionCallContent("provider-call", "Read",
                new Dictionary<string, object?> { ["file_path"] = "notes.txt" })];
            return new StepEnvelope("requesting read");
        }), engineVersion);
        var progress = new List<ConversationProgress>();
        var waiting = await processor.ProcessAsync(start, "dev", null, (_, _) => Task.CompletedTask,
            (p, _, _) => { progress.Add(p); return Task.CompletedTask; }, CancellationToken.None);
        var paused = Assert.Single(progress, p => p.Kind == ConversationEventKind.MissionHandsRequested);
        var request = paused.MissionHandsRequest!;
        var resume = start with
        {
            CommandId = ConversationDeterministicIds.MissionHandsContinuation(request.ToolRequestId),
            Kind = ConversationCommandKind.ContinueAfterTool,
            ToolResult = new ConversationToolResult(request.ToolRequestId, "file contents", false),
            OpaqueContinuation = paused.OpaqueContinuation,
            ProviderToolCallId = request.ProviderToolCallId,
        };
        return (resume, waiting, request);
    }

    private static void AssertExplicitFailure(WorkerSessionState final, List<ConversationProgress> published, string reason)
    {
        Assert.Equal(WorkerSessionPhase.Terminal, final.Phase);
        var error = Assert.Single(published, progress => progress.Kind == ConversationEventKind.Error);
        Assert.Contains(reason, error.Reason, StringComparison.Ordinal);
        Assert.Contains("retry the turn", error.Reason, StringComparison.Ordinal);
        Assert.Equal(ConversationRunStatus.Failed, published[^1].RunStatus);
    }

    internal static DurableMissionPackage Package(bool agent = false, string prompt = "{{task}}", string? profile = null)
    {
        var mission = "mission Durable(task) = {\n    Researcher" + (profile is null ? "" : $" using {profile}") + "\n}\n";
        var expert = "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\n" + (agent ? "role: agent\n" : "") + "---\n" + prompt;
        var entry = new DurableResolvedExpert("Researcher", "inline", "experts/Researcher/expert.md", Hash(expert), expert);
        var input = new DurableMissionPackageInput(1, "", mission, "Durable", "task", [
            new DurableResolvedExpertInput(entry.Name, entry.LockSource, entry.LockPath, entry.LockHash, entry.ExpertMarkdown)]);
        return new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(input), mission, "Durable", "task", [entry]);
    }

    private static string Hash(string value) => "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
