using System.Runtime.CompilerServices;
using ForgeMission.Core.Experts;
using ForgeMission.Core.Runtime;
using ForgeMission.Runner.Contracts;
using ForgeMission.Runner.Settlement;
using Microsoft.Extensions.Logging.Abstractions;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.Runner.Tests;

public sealed class MissionRunHandlerTests : IDisposable
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Output_filename_limit_counts_UTF8_bytes_independently_of_relative_path(bool tooLong)
    {
        var package = Conversations.GenericDurableMissionProcessorTests.Package();
        Assert.True(ForgeMission.Runner.Conversations.GenericDurableMissionExecutor.TryPackage(package, out var validated, out var reason), reason);
        using var workspace = await RunWorkspace.CreateAsync(new([], []), validated!, (_, _) => throw new InvalidOperationException(), default);
        var directory = workspace.ExecutionWorkspace!.GetStepOutputDirectory("filename-boundary", 1);
        Directory.CreateDirectory(directory);
        var name = new string('é', 64) + (tooLong ? "a" : "");
        Assert.Equal(tooLong ? 129 : 128, System.Text.Encoding.UTF8.GetByteCount(name));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(Path.GetRelativePath(workspace.Root, Path.Combine(directory, name))) < 256);
        await File.WriteAllBytesAsync(Path.Combine(directory, name), [1]);
        if (tooLong)
            await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.CollectStepOutputsAsync(Guid.NewGuid(), "filename-boundary", 1, default));
        else
            Assert.Equal(name, Assert.Single(await workspace.CollectStepOutputsAsync(Guid.NewGuid(), "filename-boundary", 1, default)).Artifact.FileName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Produced_files_register_for_later_exec_or_fail_before_exceeding_count(bool exceedCount)
    {
        const string source = "mission Durable(task) = { Reader }";
        const string markdown = "---\nname: Reader\nkind: exec\ncommand: python3\ninputs: [task]\noutputKey: text\ninput: task\noutput: answer\nargs: [\"-c\", \"import json,sys; i=json.load(sys.stdin); print(json.dumps({'text':str(list(open(i['task'],'rb').read()))}))\"]\n---\nRead.";
        var expert = new DurableResolvedExpert("Reader", "inline", "experts/Reader/expert.md", "sha256:" +
            ConversationBodies.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(markdown)), markdown);
        var input = new DurableMissionPackageInput(1, "", source, "Durable", "task", [
            new(expert.Name, expert.LockSource, expert.LockPath, expert.LockHash, expert.ExpertMarkdown)]);
        var package = new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(input), source, "Durable", "task", [expert]);
        Assert.True(ForgeMission.Runner.Conversations.GenericDurableMissionExecutor.TryPackage(package, out var validated, out var reason), reason);
        using var workspace = await RunWorkspace.CreateAsync(new([], []), validated!, (_, _) => throw new InvalidOperationException(), default);
        var directory = workspace.ExecutionWorkspace!.GetStepOutputDirectory("earlier-step", 1);
        Directory.CreateDirectory(directory);
        for (var index = 0; index < (exceedCount ? 33 : 1); index++)
            await File.WriteAllBytesAsync(Path.Combine(directory, $"result{index}.bin"), [0, 255, 128]);
        if (exceedCount)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.CollectStepOutputsAsync(Guid.NewGuid(), "earlier-step", 1, default));
            Assert.Empty(workspace.ExecutionWorkspace.ArtifactPaths);
            return;
        }
        var output = Assert.Single(await workspace.CollectStepOutputsAsync(Guid.NewGuid(), "earlier-step", 1, default));
        workspace.RegisterOutput(output.Artifact);
        Assert.Equal(output.Artifact.Content!.Sha256, workspace.ExecutionWorkspace.ArtifactPaths[output.Artifact.RelativePath!]);
        var executor = new ForgeMission.Runner.Conversations.GenericDurableMissionExecutor(new Dictionary<string, IExpertRunner>());
        var result = await executor.RunAsync(package, new Dictionary<string, string> { ["task"] = output.Artifact.RelativePath! },
            workspace.ExecutionWorkspace, new ChatHistory([]), MissionHandsProfile.NoHands, (_, _) => Task.CompletedTask, default);
        Assert.Equal(MissionStatus.Pass, result.Status);
        Assert.Contains("0, 255, 128", result.Text);
    }

    [Fact]
    public async Task Durable_workspace_uses_verified_relative_paths_and_cleans_segment_files()
    {
        var bytes = new byte[] { 0, 255, 128 };
        var reference = new MissionContentReference(Guid.NewGuid(), bytes.Length, ConversationBodies.Sha256Hex(bytes),
            "application/pdf", MissionContentKind.Input);
        var inputs = new MissionNamedInputs([], new() { ["task"] = reference });
        var package = Conversations.GenericDurableMissionProcessorTests.Package();
        Assert.True(ForgeMission.Runner.Conversations.GenericDurableMissionExecutor.TryPackage(package, out var validated, out var reason), reason);
        var workspace = await RunWorkspace.CreateAsync(inputs, validated!, (_, _) => Task.FromResult(bytes), default);
        var root = workspace.Root;
        using (workspace)
        {
            Assert.Equal("inputs/task/content.pdf", workspace.ContextVars["task"]);
            Assert.Equal(reference.Sha256, workspace.ExecutionWorkspace!.ArtifactPaths["inputs/task/content.pdf"]);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(root, "inputs", "task", "content.pdf")));
            Assert.Equal(package.ResolvedExperts[0].ExpertMarkdown,
                await File.ReadAllTextAsync(Path.Combine(root, "experts", "Researcher", "expert.md")));
        }
        Assert.False(Directory.Exists(root));
    }

    private readonly string _missionDirectory =
        Path.Combine(Path.GetTempPath(), $"forge-runner-one-shot-{Guid.NewGuid():N}");

    [Fact]
    public async Task One_shot_run_offers_the_agent_no_tools_and_returns_the_terminal_result()
    {
        var runner = new ScriptedExpertRunner();
        var handler = NewHandler(await CreateRegistryAsync(), runner);

        var response = await handler.RunAsync(Request(), CancellationToken.None);

        Assert.NotNull(response);
        Assert.True(response.Verified);
        Assert.Equal("terminal verifier result", response.AgentText);
        Assert.Collection(
            response.Trace,
            step => Assert.Equal("Enrich", step.ExpertName),
            step => Assert.Equal("Answerer", step.ExpertName),
            step => Assert.Equal("Verify", step.ExpertName));
        Assert.Equal(1, runner.EnrichCalls);
        Assert.Equal(1, runner.AgentCalls);
        Assert.Equal(1, runner.VerifyCalls);
        Assert.False(runner.AgentWasOfferedTools);
        Assert.False(runner.AgentSawConversation);
    }

    [Fact]
    public async Task Terminal_failure_keeps_the_safe_generic_projection()
    {
        var runner = new ScriptedExpertRunner { FailVerification = true };
        var handler = NewHandler(await CreateRegistryAsync(), runner);

        var failed = await handler.RunAsync(Request(), CancellationToken.None);

        Assert.NotNull(failed);
        Assert.False(failed.Verified);
        Assert.Equal("Could not verify: verifier rejected the unsupported claim.", failed.AgentText);
        Assert.DoesNotContain("raw provider detail", failed.AgentText, StringComparison.OrdinalIgnoreCase);
        Assert.Collection(
            failed.Trace,
            step => Assert.Equal("Enrich", step.ExpertName),
            step => Assert.Equal("Answerer", step.ExpertName),
            step => Assert.Equal("Verify", step.ExpertName));
    }

    [Fact]
    public async Task Run_with_a_member_settles_one_segment_under_the_callers_run_id()
    {
        var publisher = new RecordingPublisher();
        var handler = NewHandler(await CreateRegistryAsync(), new ScriptedExpertRunner(), publisher);
        var member = Guid.NewGuid();

        await handler.RunAsync(Request() with { MemberId = member, RunId = "client-token-1" }, CancellationToken.None);

        var settlement = Assert.Single(publisher.Sent);
        Assert.Equal(member, settlement.MemberId);
        Assert.Equal("client-token-1", settlement.RunId);
        Assert.Equal("0", settlement.Segment);
        Assert.Equal("Task", settlement.MissionRef);
    }

    [Fact]
    public async Task Run_without_a_member_is_not_settled()
    {
        var publisher = new RecordingPublisher();
        var handler = NewHandler(await CreateRegistryAsync(), new ScriptedExpertRunner(), publisher);

        var response = await handler.RunAsync(Request(), CancellationToken.None);

        Assert.NotNull(response);
        Assert.Empty(publisher.Sent);
    }

    [Fact]
    public async Task Failed_settlement_send_still_returns_the_answer()
    {
        var publisher = new RecordingPublisher { Fail = true };
        var handler = NewHandler(await CreateRegistryAsync(), new ScriptedExpertRunner(), publisher);

        var response = await handler.RunAsync(Request() with { MemberId = Guid.NewGuid() }, CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal("terminal verifier result", response.AgentText);
        Assert.Equal(1, publisher.Attempts);
    }

    [Fact]
    public async Task Streamed_run_with_a_member_settles_once()
    {
        var publisher = new RecordingPublisher();
        var handler = NewHandler(await CreateRegistryAsync(), new ScriptedExpertRunner(), publisher);

        var events = new List<RunStreamEvent>();
        await foreach (var evt in handler.RunStreamAsync(Request() with { MemberId = Guid.NewGuid() }, CancellationToken.None))
            events.Add(evt);

        Assert.Contains(events, e => e.Type == "result");
        var settlement = Assert.Single(publisher.Sent);
        Assert.Equal("0", settlement.Segment);
        Assert.False(string.IsNullOrWhiteSpace(settlement.RunId));
    }

    [Fact]
    public async Task Door_call_settles_to_the_member_forge_api_put_in_the_header()
    {
        var publisher = new RecordingPublisher();
        var member = Guid.NewGuid();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Headers[MemberIdHeader.Name] = member.ToString();
        var door = new MissionDoorClient(
            await CreateRegistryAsync(),
            fullConversation: false,
            new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = http },
            new RunSettlementReporter(publisher, NullLogger<RunSettlementReporter>.Instance),
            NullLogger.Instance);

        // The settlement is sent whether the mission answers or fails: tokens may already be spent.
        await Record.ExceptionAsync(() => door.GetResponseAsync(
            [new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "hello")]));

        var settlement = Assert.Single(publisher.Sent);
        Assert.Equal(member, settlement.MemberId);
        Assert.Equal("Task", settlement.MissionRef);
        Assert.Equal("0", settlement.Segment);
    }

    private static MissionRunHandler NewHandler(
        RunnerRegistry registry, ScriptedExpertRunner runner, RecordingPublisher? publisher = null) => new(
        registry,
        new EmptyArtifactStore(),
        new RunSettlementReporter(publisher ?? new RecordingPublisher(), NullLogger<RunSettlementReporter>.Instance),
        NullLogger<MissionRunHandler>.Instance,
        (_, _) => runner);

    internal sealed class RecordingPublisher : IRunSettlementPublisher
    {
        public bool Fail { get; init; }
        public int Attempts { get; private set; }
        public List<RunSettlement> Sent { get; } = [];

        public Task PublishAsync(RunSettlement settlement, CancellationToken ct)
        {
            Attempts++;
            if (Fail)
                throw new InvalidOperationException("Simulated Service Bus send failure.");
            Sent.Add(settlement);
            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_missionDirectory))
            Directory.Delete(_missionDirectory, recursive: true);
    }

    private async Task<RunnerRegistry> CreateRegistryAsync()
    {
        Directory.CreateDirectory(_missionDirectory);
        await File.WriteAllTextAsync(Path.Combine(_missionDirectory, "mission.mcl"), """
            mission Task(goal) = {
              Enrich
              -> Answerer
              -> Verify
            }

            output(Task)
            """);
        await File.WriteAllTextAsync(Path.Combine(_missionDirectory, "mcl.lock"), """
            version: 1
            experts:
              Enrich:
                source: experts
                path: experts/Enrich/expert.md
              Answerer:
                source: experts
                path: experts/Answerer/expert.md
              Verify:
                source: experts
                path: experts/Verify/expert.md
            """);
        await WriteExpertAsync("Enrich", role: null);
        await WriteExpertAsync("Answerer", role: "agent");
        await WriteExpertAsync("Verify", role: null);

        return await RunnerRegistry.LoadAsync(
            [("Task", "one-shot test mission", Path.Combine(_missionDirectory, "mission.mcl"))]);
    }

    private Task WriteExpertAsync(string name, string? role)
    {
        var directory = Path.Combine(_missionDirectory, "experts", name);
        Directory.CreateDirectory(directory);
        return File.WriteAllTextAsync(Path.Combine(directory, "expert.md"), $$"""
            ---
            name: {{name}}
            input: text
            output: text
            {{(role is null ? "" : $"role: {role}")}}
            ---
            {{name}} prompt
            """);
    }

    private static RunRequest Request() => new(
        MissionLabel: "Task",
        Goal: "Read notes.txt and report the result.",
        Vars: null,
        Policy: RunPolicy.Trusted);

    private sealed class ScriptedExpertRunner : IExpertRunner
    {
        public bool FailVerification { get; init; }
        public int EnrichCalls { get; private set; }
        public int AgentCalls { get; private set; }
        public int VerifyCalls { get; private set; }
        public bool AgentWasOfferedTools { get; private set; }
        public bool AgentSawConversation { get; private set; }

        public Task<StepEnvelope> RunAsync(
            ExpertDefinition expert,
            Dictionary<string, object> context,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Respond(expert, context));
        }

        public async IAsyncEnumerable<string> StreamAsync(
            ExpertDefinition expert,
            Dictionary<string, object> context,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            yield return Respond(expert, context).Text;
            await Task.CompletedTask;
        }

        private StepEnvelope Respond(ExpertDefinition expert, Dictionary<string, object> context) => expert.Name switch
        {
            "Enrich" => Enrich(),
            "Answerer" => RespondAsAgent(context),
            "Verify" => Verify(),
            _ => throw new InvalidOperationException($"Unexpected expert '{expert.Name}'.")
        };

        private StepEnvelope Enrich()
        {
            EnrichCalls++;
            return new StepEnvelope("enriched context");
        }

        private StepEnvelope RespondAsAgent(Dictionary<string, object> context)
        {
            AgentCalls++;
            AgentWasOfferedTools |= context.ContainsKey("tools");
            AgentSawConversation |= context.ContainsKey("conversation");
            return new StepEnvelope("answer drafted");
        }

        private StepEnvelope Verify()
        {
            VerifyCalls++;
            if (FailVerification)
                return new StepEnvelope(
                    "raw provider detail: terminal verifier payload",
                    "fail",
                    "verifier rejected the unsupported claim.");
            return new StepEnvelope("terminal verifier result");
        }
    }

    private sealed class EmptyArtifactStore : IRunnerArtifactStore
    {
        public Task<RunArtifact> SaveAsync(RunArtifactWriteRequest request, Stream content, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<RunnerArtifactRead?> OpenAsync(string artifactId, CancellationToken ct) =>
            Task.FromResult<RunnerArtifactRead?>(null);

        public Task DeleteAsync(string artifactId, CancellationToken ct) => Task.CompletedTask;
    }
}
