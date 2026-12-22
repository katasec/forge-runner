using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeMission.Runner.Conversations;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Adapters;
using ForgeMission.Core.Runtime;
using Microsoft.Extensions.AI;

namespace ForgeMission.Runner.Tests.Conversations;

public sealed class GenericDurableMissionProcessorTests
{
    [Fact]
    public async Task Queued_delta_at_trace_boundary_preserves_prior_artifact_failure()
    {
        var bus = new FakeConversationBus { FailFact = fact => fact.Kind == ConversationEventKind.Artifact };
        var command = bus.Start(Launch(Package()));
        Assert.True(GenericDurableMissionExecutor.TryPackage(command.Launch!.Package, out var package, out var reason), reason);
        using var workspace = await RunWorkspace.CreateAsync(new([], []), package!, (_, _) => throw new InvalidOperationException(), default);
        var directory = workspace.ExecutionWorkspace!.GetStepOutputDirectory("producer", 1);
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Combine(directory, "result.bin"), [1]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.BeforePublishAsync = async (fact, ct) =>
        {
            if (fact.Kind != ConversationEventKind.Artifact) return;
            entered.SetResult();
            await release.Task.WaitAsync(ct);
        };
        WorkerSessionState state = new(command.CommandId, command.RunId, WorkerSessionPhase.ExecutingProvider, 0, null);
        Func<WorkerSessionState, CancellationToken, Task> save = (value, _) => { state = value; return Task.CompletedTask; };
        // Core 0.1.8 parallel branches do not stream. Exercise the existing private trace boundary directly, without a production hook.
        var owner = typeof(MissionCommandProcessor);
        var outbox = Activator.CreateInstance(owner.GetNestedType("Outbox", System.Reflection.BindingFlags.NonPublic)!, command, "dev", save, bus)!;
        var deltas = Activator.CreateInstance(owner.GetNestedType("DeltaPublisher", System.Reflection.BindingFlags.NonPublic)!, command, "dev", bus,
            new ConversationDeltaBatcher(TimeProvider.System), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)!;
        var publish = owner.GetMethod("PublishTraceAsync", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        using var gate = new SemaphoreSlim(1, 1);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        async Task Trace(PipelineTraceEvent trace)
        {
            await gate.WaitAsync(deadline.Token);
            try { await (Task<WorkerSessionState>)publish.Invoke(null, [command, state, trace, workspace, outbox, deltas, deadline.Token])!; }
            finally { gate.Release(); }
        }
        var artifact = Trace(new PipelineStepCompleted("Durable", ["Durable"], "Producer", "exec", 1, new StepEnvelope("done")) { StepKey = "producer" });
        Task delta = Task.CompletedTask;
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            delta = Trace(new PipelineStepDelta("Durable", ["Durable"], "Sibling", "llm", 1, "queued") { StepKey = "sibling" });
            Assert.False(delta.IsCompleted);
            release.SetResult();
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => artifact);
            Assert.Contains("Service Bus unavailable", failure.Message);
            Assert.Same(failure, await Assert.ThrowsAnyAsync<Exception>(() => delta));
            Assert.DoesNotContain(bus.Facts, fact => fact.Kind == ConversationEventKind.ParticipantDelta);
            Assert.Equal(ConversationEventKind.Artifact, JsonSerializer.Deserialize(state.PendingProgressJson!,
                ConversationContractsJsonContext.Default.ConversationProgress)!.Kind);
        }
        finally
        {
            release.TrySetResult();
            deadline.Cancel();
            try { await Task.WhenAll(artifact, delta); } catch (Exception) { /* Assertions above own the expected publication failure. */ }
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(17, false)]
    public async Task Parallel_outputs_serialize_delayed_publication_pending_state_and_aggregate_reservations(int files, bool failPublish)
    {
        var barrier = Path.Combine(Path.GetTempPath(), "forge-output-barrier-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(barrier);
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(ParallelOutputPackage(files)), barrier);
        var entered = new TaskCompletionSource<ConversationProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var artifactPublishes = 0;
        bus.BeforePublishAsync = async (fact, ct) =>
        {
            if (fact.Kind != ConversationEventKind.Artifact || Interlocked.Increment(ref artifactPublishes) != 1) return;
            entered.SetResult(fact);
            await release.Task.WaitAsync(ct);
        };
        bus.FailFact = fact => failPublish && fact.Kind == ConversationEventKind.Artifact && artifactPublishes == 1;
        WorkerSessionState? saved = null;
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = processor.ProcessAsync(command, "dev", null, (state, _) =>
            { saved = state; return Task.CompletedTask; }, bus, bus.ReadAsync, deadline.Token);
        try
        {
            var pending = await entered.Task.WaitAsync(deadline.Token);
            Assert.True(File.Exists(Path.Combine(barrier, "Left")) && File.Exists(Path.Combine(barrier, "Right")));
            Assert.Equal(pending.EventId, JsonSerializer.Deserialize(saved!.PendingProgressJson!,
                ConversationContractsJsonContext.Default.ConversationProgress)!.EventId);
            Assert.DoesNotContain(bus.Facts, fact => fact.Kind == ConversationEventKind.Artifact);
            release.SetResult();
            if (failPublish)
            {
                await Assert.ThrowsAnyAsync<Exception>(() => run);
                Assert.Equal(pending.EventId, JsonSerializer.Deserialize(saved!.PendingProgressJson!,
                    ConversationContractsJsonContext.Default.ConversationProgress)!.EventId);
                var chunksBefore = bus.ContentChunks.Count;
                bus.FailFact = _ => false;
                await ProcessAsync(new MissionCommandProcessor(new ThrowingExpertRunner()), command, saved, bus);
                Assert.Equal(chunksBefore, bus.ContentChunks.Count);
                Assert.Equal(pending.EventId, Assert.Single(bus.Facts, fact => fact.Kind == ConversationEventKind.Artifact).EventId);
                Assert.Equal(ConversationRunStatus.Interrupted, bus.Facts[^1].RunStatus);
                return;
            }
            var final = await run;
            var artifacts = bus.Facts.Where(fact => fact.Kind == ConversationEventKind.Artifact).ToArray();
            Assert.Equal(files == 1 ? 2 : 17, artifacts.Length);
            Assert.Equal(artifacts.Length, bus.ContentChunks.Count);
            Assert.Equal(bus.Facts.Count, bus.Facts.Select(fact => fact.EventId).Distinct().Count());
            Assert.Equal(Enumerable.Range(0, bus.Facts.Count).Select(index => ConversationDeterministicIds.Progress(command.CommandId, index)),
                bus.Facts.Select(fact => fact.EventId));
            Assert.Null(final.PendingProgressJson);
            Assert.Equal(bus.Facts.Count, final.NextProgressOrdinal);
            Assert.Equal(files == 1 ? ConversationRunStatus.Completed : ConversationRunStatus.Failed, bus.Facts[^1].RunStatus);
            if (files == 1)
                Assert.Equal(new byte[] { 1, 2 }, bus.ContentChunks.Select(chunk => Assert.Single(chunk.Bytes.ToArray())).Order().ToArray());
            else
                Assert.Contains("32-file", bus.Text(Assert.Single(bus.Facts, fact => fact.Kind == ConversationEventKind.Error).Reason));
        }
        finally
        {
            release.TrySetResult();
            deadline.Cancel();
            try { await run; } catch (Exception) { /* The assertions above own the expected publication failure. */ }
            Directory.Delete(barrier, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Authored_package_runs_without_worker_catalog_or_image_content(bool normalizedText)
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(Package()));
        if (normalizedText)
            command = command with { NamedInputs = bus.AddCommandBody(command.CommandId, "mission-inputs", "{\"strings\":{\"task\":\"hello\"},\"artifacts\":{}}") };
        var processor = new MissionCommandProcessor(new FakeExpertRunner((_, context) =>
            new StepEnvelope($"answer:{context["task"]}")));

        var state = await ProcessAsync(processor, command, null, bus);

        Assert.Equal(WorkerSessionPhase.Terminal, state.Phase);
        Assert.Contains(bus.Facts, progress => progress.Kind == ConversationEventKind.ParticipantMessage && bus.Text(progress.Text) == "answer:hello");
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
    }

    [Fact]
    public async Task Explicit_named_strings_reach_the_existing_executor()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(Package()));
        var named = bus.AddCommandBody(command.CommandId, "mission-inputs", "{\"strings\":{\"task\":\"named hello\"},\"artifacts\":{}}");
        command = command with { Goal = named, NamedInputs = named };
        var processor = new MissionCommandProcessor(new FakeExpertRunner((_, context) => new StepEnvelope($"answer:{context["task"]}")));
        await ProcessAsync(processor, command, null, bus);
        Assert.Contains(bus.Facts, item => bus.Text(item.Text) == "answer:named hello");
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
    }

    [Fact]
    public async Task Binary_input_is_relative_and_rematerialized_on_fresh_runner_resume()
    {
        var bus = new FakeConversationBus();
        var bytes = new byte[] { 0, 255, 128 };
        var reference = new MissionContentReference(Guid.NewGuid(), bytes.Length, ConversationBodies.Sha256Hex(bytes), "application/octet-stream", MissionContentKind.Input);
        var package = Package(agent: true);
        var asset = new DurableMissionAsset("experts/Researcher/data.bin", "application/octet-stream", bytes, "sha256:" + ConversationBodies.Sha256Hex(bytes));
        var packageInput = new DurableMissionPackageInput(1, "", package.MissionSource, package.RootMissionName, package.RootInputName,
            package.ResolvedExperts.Select(expert => new DurableResolvedExpertInput(expert.Name, expert.LockSource, expert.LockPath, expert.LockHash, expert.ExpertMarkdown)).ToArray(),
            [new(asset.Path, asset.ContentType, asset.Bytes, asset.Sha256)]);
        package = package with { Assets = [asset], PackageHash = DurableMissionPackageValidator.ComputeHash(packageInput) };
        var start = bus.Start(Launch(package, MissionHandsProfile.ProjectWorkspace));
        var named = bus.AddCommandBody(start.CommandId, "mission-inputs", JsonSerializer.Serialize(
            new MissionNamedInputs([], new() { ["task"] = reference }), ConversationContractsJsonContext.StrictMissionInputs.MissionNamedInputs));
        start = start with { Goal = named, NamedInputs = named };
        var reads = 0;
        Task<byte[]> Read(MissionContentReference item, CancellationToken ct)
        { Assert.Equal(reference, item); reads++; return Task.FromResult(bytes); }
        string? firstDirectory = null;
        var first = new MissionCommandProcessor(new FakeExpertRunner((expert, context) =>
        {
            firstDirectory = expert.ExpertDirectory;
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(firstDirectory!, "data.bin")));
            Assert.Equal("inputs/task/content.bin", context["task"]);
            context["tool_calls"] = (IReadOnlyList<FunctionCallContent>)[new FunctionCallContent("provider-call", "Read",
                new Dictionary<string, object?> { ["file_path"] = "notes.txt" })];
            return new StepEnvelope("requesting read");
        }), "same-engine");
        var waiting = await first.ProcessAsync(start, "dev", null, (_, _) => Task.CompletedTask, bus, bus.ReadAsync, default, Read);
        var paused = Assert.Single(bus.Facts, item => item.Kind == ConversationEventKind.MissionHandsRequested);
        var resume = bus.Resume(start, paused, "tool answer");
        Assert.False(Directory.Exists(firstDirectory));
        string? freshDirectory = null;
        var fresh = new MissionCommandProcessor(new FakeExpertRunner((expert, context) =>
        {
            freshDirectory = expert.ExpertDirectory;
            Assert.NotEqual(firstDirectory, freshDirectory);
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(freshDirectory!, "data.bin")));
            Assert.Equal("inputs/task/content.bin", context["task"]);
            return new StepEnvelope("resumed");
        }), "same-engine");
        await fresh.ProcessAsync(resume, "dev", waiting, (_, _) => Task.CompletedTask, bus, bus.ReadAsync, default, Read);
        Assert.False(Directory.Exists(freshDirectory));
        Assert.Equal(2, reads);
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
    }

    [Fact]
    public async Task Staged_binary_reaches_Core_exec_with_expert_cwd_relative_context_and_segment_cleanup()
    {
        const string mission = "mission Durable(task) = {\n Extract -> Researcher\n}\n";
        const string script = "import json,os,sys; i=json.load(sys.stdin); p=i['task']; o=os.environ['FORGE_OUTPUT_DIR']; open(os.path.join(o,'result.bin'),'wb').write(bytes([0,255,128])); os.mkdir(os.path.join(o,'nested')); open(os.path.join(o,'nested','ignored.txt'),'w').write('ignored'); os.name!='nt' and os.mkfifo(os.path.join(o,'ignored.fifo')); os.name!='nt' and os.symlink(p,os.path.join(o,'ignored.link')); print(json.dumps({'result':{'bytes':list(open(p,'rb').read()),'asset':list(open('data.bin','rb').read()),'cwd':os.getcwd(),'cwd_matches':os.path.samefile(os.getcwd(),os.path.join(os.environ['FORGE_WORK_DIR'],'experts','Extract')),'path':p,'work':os.environ['FORGE_WORK_DIR']}}))";
        var extract = "---\nname: Extract\nkind: exec\ninput: task\noutput: result\ncommand: python3\ninputKeys:\n  - task: string\noutputKeys:\n  - result: object\nargs: " +
            JsonSerializer.Serialize(new[] { "read.py" }) + "\n---\nRead the staged input.";
        const string researcher = "---\nname: Researcher\nkind: llm\ninput: result\noutput: answer\ninputKeys:\n  - result: object\n---\n{{result}}";
        DurableResolvedExpert[] experts = [
            new("Extract", "inline", "experts/Extract/expert.md", Hash(extract), extract),
            new("Researcher", "inline", "experts/Researcher/expert.md", Hash(researcher), researcher)];
        var scriptBytes = Encoding.UTF8.GetBytes(script);
        DurableMissionAsset[] assets = [
            new("experts/Extract/read.py", "text/x-python", scriptBytes, "sha256:" + ConversationBodies.Sha256Hex(scriptBytes)),
            new("experts/Extract/data.bin", "application/octet-stream", [42, 0, 255], "sha256:" + ConversationBodies.Sha256Hex([42, 0, 255]))];
        var input = new DurableMissionPackageInput(1, "", mission, "Durable", "task", experts.Select(expert =>
            new DurableResolvedExpertInput(expert.Name, expert.LockSource, expert.LockPath, expert.LockHash, expert.ExpertMarkdown)).ToArray(), assets.Select(asset => new DurableMissionAssetInput(asset.Path, asset.ContentType, asset.Bytes, asset.Sha256)).ToArray());
        var package = new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(input), mission, "Durable", "task", experts, assets);
        byte[] bytes = [0, 255, 128];
        var reference = new MissionContentReference(Guid.NewGuid(), bytes.Length, ConversationBodies.Sha256Hex(bytes),
            "application/octet-stream", MissionContentKind.Input);
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(package));
        var named = bus.AddCommandBody(command.CommandId, "mission-inputs", JsonSerializer.Serialize(
            new MissionNamedInputs([], new() { ["task"] = reference }), ConversationContractsJsonContext.StrictMissionInputs.MissionNamedInputs));
        command = command with { Goal = named, NamedInputs = named };
        string? scratch = null;
        var processor = new MissionCommandProcessor(new FakeExpertRunner((expert, context) =>
        {
            Assert.Equal("Researcher", expert.Name);
            Assert.Equal("inputs/task/content.bin", context["task"]);
            var value = Assert.IsType<JsonElement>(context["result"]);
            Assert.Equal(bytes, value.GetProperty("bytes").EnumerateArray().Select(item => item.GetByte()).ToArray());
            Assert.Equal(new byte[] { 42, 0, 255 }, value.GetProperty("asset").EnumerateArray().Select(item => item.GetByte()).ToArray());
            scratch = value.GetProperty("work").GetString()!;
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(scratch, "experts", "Extract", "read.py")));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(scratch, "experts", "Extract", "data.bin")));
            }
            Assert.True(value.GetProperty("cwd_matches").GetBoolean());
            Assert.EndsWith(Path.Combine("experts", "Extract"), value.GetProperty("cwd").GetString(), StringComparison.Ordinal);
            Assert.Equal(Path.Combine(scratch, "inputs", "task", "content.bin"), value.GetProperty("path").GetString());
            Assert.True(File.Exists(Path.Combine(scratch, "experts", "Extract", "expert.md")));
            return new StepEnvelope("read staged bytes");
        }));

        await processor.ProcessAsync(command, "dev", null, (_, _) => Task.CompletedTask, bus, bus.ReadAsync, default,
            (item, _) => { Assert.Equal(reference, item); return Task.FromResult(bytes); });

        Assert.True(scratch is not null, string.Join("; ", bus.Facts.Select(item => bus.Text(item.Reason))));
        Assert.False(Directory.Exists(scratch));
        Assert.True(bus.Facts[^1].RunStatus == ConversationRunStatus.Completed, string.Join("; ", bus.Facts.Select(item => bus.Text(item.Reason))));
        var artifactFact = Assert.Single(bus.Facts, item => item.Kind == ConversationEventKind.Artifact);
        var artifact = artifactFact.Artifact!;
        Assert.Equal(MissionContentKind.Output, artifact.Content!.Kind);
        Assert.StartsWith("outputs/", artifact.RelativePath);
        Assert.EndsWith("/1/result.bin", artifact.RelativePath);
        Assert.Equal(new byte[] { 0, 255, 128 }, Assert.Single(bus.ContentChunks).Bytes.ToArray());
        Assert.Equal(ConversationBodies.Sha256Hex([0, 255, 128]), artifact.Content.Sha256);
        Assert.True(bus.Sent.IndexOf(bus.ContentChunks[0]) < bus.Sent.IndexOf(artifactFact));
        Assert.Contains(bus.Facts, item => bus.Text(item.Text) == "read staged bytes");
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
    }

    [Fact]
    public async Task Binary_read_failure_saves_and_publishes_nothing()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(Package()));
        var reference = new MissionContentReference(Guid.NewGuid(), 1, ConversationBodies.Sha256Hex([255]), "application/octet-stream", MissionContentKind.Input);
        var named = bus.AddCommandBody(command.CommandId, "mission-inputs", JsonSerializer.Serialize(
            new MissionNamedInputs([], new() { ["task"] = reference }), ConversationContractsJsonContext.StrictMissionInputs.MissionNamedInputs));
        command = command with { Goal = named, NamedInputs = named };
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner());
        await Assert.ThrowsAsync<ConversationBodyReadException>(() => processor.ProcessAsync(command, "dev", null,
            (_, _) => throw new InvalidOperationException("No save expected."), bus, bus.ReadAsync, default,
            (_, _) => throw new ConversationBodyReadException(ConversationBodyReadFailure.Status, "not found")));
        Assert.Empty(bus.Sent);
    }
    [Fact]
    public async Task Earlier_turns_reach_the_run_as_chat_history_and_the_goal_stays_the_root_input()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(Package()), "what is my name?", EarlierTurns);
        ChatHistory? seen = null;
        var processor = new MissionCommandProcessor(new FakeExpertRunner((_, context) =>
        {
            seen = context.GetValueOrDefault(ChatHistory.ContextKey) as ChatHistory;
            return new StepEnvelope($"answer:{context["task"]}|{context["output"]}");
        }));

        await ProcessAsync(processor, command, null, bus);

        Assert.Contains(bus.Facts, progress => progress.Kind == ConversationEventKind.ParticipantMessage &&
            bus.Text(progress.Text) == "answer:what is my name?|what is my name?");
        AssertEarlierTurns(seen);
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
    }

    [Fact]
    public async Task A_first_turn_carries_an_empty_chat_history_so_the_goal_is_step_ones_input()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(Package(prompt: "You are a helpful assistant.")), goal: "show me a hello world golang app");
        ChatHistory? seen = null;
        var processor = new MissionCommandProcessor(new FakeExpertRunner((_, context) =>
        {
            seen = context.GetValueOrDefault(ChatHistory.ContextKey) as ChatHistory;
            return new StepEnvelope($"answer:{context["output"]}");
        }));

        await ProcessAsync(processor, command, null, bus);

        Assert.NotNull(seen);
        Assert.Empty(seen!.Messages);
        Assert.Contains(bus.Facts, progress => bus.Text(progress.Text) == "answer:show me a hello world golang app");
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
    }

    [Fact]
    public async Task A_first_turn_sends_the_model_the_system_prompt_and_the_goal_only()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(Package(prompt: "You are a helpful assistant.")), goal: "show me a hello world golang app");
        var model = new RecordingChatClient();
        var log = new ModelRequestShapeLoggerTests.CapturingLogger();
        var processor = new MissionCommandProcessor(new DirectExpertRunner(new ModelRequestShapeLogger(model, log)));

        await ProcessAsync(processor, command, null, bus);

        var request = Assert.Single(model.Requests);
        Assert.Equal([ChatRole.System, ChatRole.User], request.Select(m => m.Role));
        Assert.Equal("show me a hello world golang app", request[1].Text);
        Assert.Equal(["model request (stream): system + 1 messages [user]"], log.Lines);
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
    }

    [Fact]
    public async Task Client_resume_preserves_history_and_passes_the_previous_answer_to_the_next_expert()
    {
        var bus = new FakeConversationBus();
        var package = Package(followUp: true, selection: new("codex-cli", "gpt-6.3-astra"));
        var start = bus.Start(Launch(package), "question", EarlierTurns);
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner());
        var waiting = await ProcessAsync(processor, start, null, bus);
        var first = Assert.Single(bus.Facts, f => f.Kind == ConversationEventKind.MissionHandsRequested);
        var resume = bus.Resume(start, first, "first answer");

        var next = await ProcessAsync(processor, resume, waiting, bus);
        var request = bus.Facts[^1].MissionHandsRequest!;
        Assert.Equal(PipelineToolCall.ClientInference, request.ToolName);
        Assert.Equal(resume.CommandId, request.TurnAttemptId);
        var messages = JsonElement.Parse(bus.Text(request.Arguments)!).GetProperty("messages");
        Assert.Equal(["my name is Ameer", "Hi Ameer", "first answer"],
            messages.EnumerateArray().Skip(1).Select(m => m.GetProperty("text").GetString()));
        var finish = bus.Resume(resume, bus.Facts[^1], "summary");
        var terminal = await ProcessAsync(processor, finish, next, bus);

        Assert.Equal(WorkerSessionPhase.Terminal, terminal.Phase);
        Assert.Equal("summary", bus.Text(bus.Facts[^2].Text));
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
        Assert.DoesNotContain(bus.Facts, f => f.Kind == ConversationEventKind.ParticipantDelta);
        Assert.Equal(2, bus.Facts.Count(f => f.Kind == ConversationEventKind.ParticipantStarted));
    }

    [Theory]
    [InlineData("start-profile", "NoHands")]
    [InlineData("resume-profile", "NoHands")]
    [InlineData("wrong-call", "InvalidContinuation")]
    [InlineData("blank", "nonblank")]
    public async Task Client_inference_rejects_invalid_profile_or_reply_without_fallback(string fault, string reason)
    {
        var bus = new FakeConversationBus();
        var package = Package(followUp: true, selection: new("claude-cli", "claude-opus-5-5"));
        var start = bus.Start(Launch(package, fault == "start-profile" ? MissionHandsProfile.ProjectWorkspace : MissionHandsProfile.NoHands));
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner());
        var state = await ProcessAsync(processor, start, null, bus);
        if (fault != "start-profile")
        {
            var pause = Assert.Single(bus.Facts, f => f.Kind == ConversationEventKind.MissionHandsRequested);
            var resume = bus.Resume(start, pause, fault == "blank" ? " " : "answer");
            if (fault == "resume-profile") resume = resume with { Launch = start.Launch! with { Profile = MissionHandsProfile.ProjectWorkspaceAndTerminal } };
            if (fault == "wrong-call") resume = resume with { ProviderToolCallId = "wrong" };
            state = await ProcessAsync(processor, resume, state, bus);
        }
        Assert.Equal(WorkerSessionPhase.Terminal, state.Phase);
        Assert.Equal(ConversationRunStatus.Failed, bus.Facts[^1].RunStatus);
        Assert.Contains(reason, bus.Text(Assert.Single(bus.Facts, f => f.Kind == ConversationEventKind.Error).Reason));
        Assert.DoesNotContain(bus.Facts, f => f.Kind == ConversationEventKind.ParticipantMessage);
    }

    [Fact]
    public async Task Cancelled_client_resume_does_not_publish_the_reply_or_request_more_work()
    {
        var bus = new FakeConversationBus();
        var start = bus.Start(Launch(Package(followUp: true, selection: new("codex-cli", "gpt-6.3-astra"))));
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner());
        var waiting = await ProcessAsync(processor, start, null, bus);
        var pause = Assert.Single(bus.Facts, f => f.Kind == ConversationEventKind.MissionHandsRequested);
        var resume = bus.Resume(start, pause, "cancelled answer");
        var before = bus.Sent.Count;
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessAsync(resume, "dev", waiting,
            (_, _) => cancellation.CancelAsync(), bus, bus.ReadAsync, cancellation.Token));
        Assert.Equal(before, bus.Sent.Count);
    }

    [Fact]
    public async Task A_resumed_first_turn_keeps_the_goal_as_its_input()
    {
        var bus = new FakeConversationBus();
        var start = bus.Start(Launch(Package(agent: true, prompt: "You are a helpful assistant."), MissionHandsProfile.ProjectWorkspace),
            goal: "read my notes");
        var inputs = new List<string?>();
        var histories = new List<ChatHistory?>();
        var processor = new MissionCommandProcessor(new FakeExpertRunner((_, context) =>
        {
            inputs.Add(context.GetValueOrDefault("output")?.ToString());
            histories.Add(context.GetValueOrDefault(ChatHistory.ContextKey) as ChatHistory);
            if (inputs.Count > 1) return new StepEnvelope("resumed answer");
            context["tool_calls"] = (IReadOnlyList<FunctionCallContent>)[new FunctionCallContent("provider-call", "Read",
                new Dictionary<string, object?> { ["file_path"] = "notes.txt" })];
            return new StepEnvelope("requesting read");
        }));
        var waiting = await ProcessAsync(processor, start, null, bus);
        var paused = Assert.Single(bus.Facts, progress => progress.Kind == ConversationEventKind.MissionHandsRequested);

        var terminal = await ProcessAsync(processor, bus.Resume(start, paused, "file contents"), waiting, bus);

        Assert.Equal(WorkerSessionPhase.Terminal, terminal.Phase);
        Assert.Equal(["read my notes", "read my notes"], inputs);
        Assert.All(histories, history => Assert.Empty(history!.Messages));
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
    }

    [Theory]
    [InlineData("user: my name is Ameer\n\nassistant: Hi Ameer")]
    [InlineData("{\"messages\":null}")]
    [InlineData("{\"messages\":[]}")]
    [InlineData("{\"messages\":[{\"role\":\"system\",\"text\":\"x\"}]}")]
    [InlineData("{\"messages\":[{\"role\":\"user\"}]}")]
    [InlineData("null")]
    public async Task A_history_body_that_is_not_a_mission_history_fails_the_turn_before_any_provider_call(string body)
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(Package()), goal: "what is my name?", missionInput: body);
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner());

        var state = await ProcessAsync(processor, command, null, bus);

        AssertExplicitFailure(state, bus, 0, MissionChatHistory.InvalidReason);
    }

    [Fact]
    public async Task A_resumed_turn_carries_the_same_chat_history()
    {
        var bus = new FakeConversationBus();
        var start = bus.Start(Launch(Package(agent: true), MissionHandsProfile.ProjectWorkspace), "read my notes", EarlierTurns);
        var seen = new List<ChatHistory?>();
        var processor = new MissionCommandProcessor(new FakeExpertRunner((_, context) =>
        {
            seen.Add(context.GetValueOrDefault(ChatHistory.ContextKey) as ChatHistory);
            if (seen.Count > 1) return new StepEnvelope("resumed answer");
            context["tool_calls"] = (IReadOnlyList<FunctionCallContent>)[new FunctionCallContent("provider-call", "Read",
                new Dictionary<string, object?> { ["file_path"] = "notes.txt" })];
            return new StepEnvelope("requesting read");
        }));
        var waiting = await ProcessAsync(processor, start, null, bus);
        var paused = Assert.Single(bus.Facts, progress => progress.Kind == ConversationEventKind.MissionHandsRequested);

        var terminal = await ProcessAsync(processor, bus.Resume(start, paused, "file contents"), waiting, bus);

        Assert.Equal(WorkerSessionPhase.Terminal, terminal.Phase);
        Assert.Equal(2, seen.Count);
        Assert.All(seen, AssertEarlierTurns);
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
    }

    [Fact]
    public async Task A_resume_whose_history_body_is_invalid_fails_the_turn_before_any_provider_call()
    {
        var (resume, waiting, bus) = await PauseAsync("engine-1");
        var invalid = resume with { MissionInput = bus.AddCommandBody(resume.CommandId, ConversationBodyFields.MissionInput, "not json") };
        var before = bus.Facts.Count;
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner(), "engine-1");

        var final = await ProcessAsync(processor, invalid, waiting, bus);

        AssertExplicitFailure(final, bus, before, MissionChatHistory.InvalidReason);
    }

    private static readonly MissionHistory EarlierTurns = new([
        new MissionHistoryMessage(MissionHistoryRole.User, "my name is Ameer"),
        new MissionHistoryMessage(MissionHistoryRole.Assistant, "Hi Ameer")]);

    private static void AssertEarlierTurns(ChatHistory? history)
    {
        Assert.NotNull(history);
        Assert.Equal([ChatRole.User, ChatRole.Assistant], history!.Messages.Select(m => m.Role));
        Assert.Equal(["my name is Ameer", "Hi Ameer"], history.Messages.Select(m => m.Text));
    }

    [Fact]
    public async Task A_step_using_anthropic_runs_on_the_anthropic_profile()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(Package(profile: "anthropic")));
        var processor = new MissionCommandProcessor(new Dictionary<string, IExpertRunner>(StringComparer.Ordinal)
        {
            ["default"] = new ThrowingExpertRunner(),
            ["anthropic"] = new FakeExpertRunner((_, context) => new StepEnvelope($"claude:{context["task"]}")),
        });

        await ProcessAsync(processor, command, null, bus);

        Assert.Contains(bus.Facts, progress => progress.Kind == ConversationEventKind.ParticipantMessage && bus.Text(progress.Text) == "claude:hello");
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
    }

    [Fact]
    public async Task A_step_using_an_unlisted_profile_is_rejected_before_runner_access()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(Package(profile: "forbidden")));
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner());

        await ProcessAsync(processor, command, null, bus);

        var error = Assert.Single(bus.Facts, progress => progress.Kind == ConversationEventKind.Error);
        Assert.Contains("'forbidden'", bus.Text(error.Reason), StringComparison.Ordinal);
        Assert.Equal(ConversationRunStatus.Failed, bus.Facts[^1].RunStatus);
    }

    [Fact]
    public async Task Tampered_package_is_rejected_before_runner_access()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(Package() with { PackageHash = "sha256:tampered" }));
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner());

        await ProcessAsync(processor, command, null, bus);

        Assert.Contains(bus.Facts, progress => progress.Kind == ConversationEventKind.Error);
        Assert.Equal(ConversationRunStatus.Failed, bus.Facts[^1].RunStatus);
    }

    [Fact]
    public async Task Root_tool_pause_becomes_an_opaque_hands_request_without_provider_transcript()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(Package(agent: true), MissionHandsProfile.ProjectWorkspace));
        var processor = new MissionCommandProcessor(RequestingReadRunner());

        var state = await ProcessAsync(processor, command, null, bus);

        var request = Assert.Single(bus.Facts, progress => progress.Kind == ConversationEventKind.MissionHandsRequested);
        Assert.Equal(WorkerSessionPhase.WaitingForHands, state.Phase);
        Assert.NotNull(request.MissionHandsRequest);
        Assert.Equal("provider-call", request.MissionHandsRequest!.ProviderToolCallId);
        Assert.Equal("notes.txt", JsonDocument.Parse(bus.Text(request.MissionHandsRequest.Arguments)!).RootElement.GetProperty("file_path").GetString());
        var continuation = bus.Text(request.OpaqueContinuation);
        Assert.False(string.IsNullOrWhiteSpace(continuation));
        Assert.DoesNotContain("providerMessages", continuation, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("originalMessages", continuation, StringComparison.OrdinalIgnoreCase);
        // The client-facing request carries no continuation; only the internal progress fact does.
        var requestJson = JsonSerializer.Serialize(request.MissionHandsRequest, ConversationContractsJsonContext.Default.MissionToolRequestWire);
        Assert.DoesNotContain("continuation", requestJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Exact_hands_result_resumes_the_generic_worker_once()
    {
        var bus = new FakeConversationBus();
        var start = bus.Start(Launch(Package(agent: true), MissionHandsProfile.ProjectWorkspace));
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
        var waiting = await ProcessAsync(processor, start, null, bus);
        var paused = Assert.Single(bus.Facts, progress => progress.Kind == ConversationEventKind.MissionHandsRequested);
        var resume = bus.Resume(start, paused, "file contents");
        var before = bus.Facts.Count;

        var terminal = await ProcessAsync(processor, resume, waiting, bus);

        var resumed = bus.Facts.Skip(before).ToList();
        Assert.Equal(WorkerSessionPhase.Terminal, terminal.Phase);
        Assert.Equal(2, calls);
        Assert.Contains(resumed, progress => bus.Text(progress.Text) == "resumed answer");
        Assert.Equal(ConversationRunStatus.Completed, resumed[^1].RunStatus);
    }

    [Theory]
    [InlineData(null, true, "ERROR [Failed]: Tool did not complete.")]
    [InlineData("Read failed.", true, "ERROR [Failed]: Read failed.")]
    [InlineData("File contents.", false, "File contents.")]
    public async Task Hands_resume_sends_the_tool_result_only_to_the_requesting_expert(
        string? toolContent, bool isError, string expectedAcknowledgement)
    {
        const string resumedReply = "The researcher completed the task.";
        var bus = new FakeConversationBus();
        var start = bus.Start(Launch(Package(agent: true, followUp: true), MissionHandsProfile.ProjectWorkspace));
        var model = new RecordingChatClient(
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("read-notes", "Read",
                new Dictionary<string, object?> { ["file_path"] = "notes.txt" })]),
            new ChatMessage(ChatRole.Assistant, resumedReply));
        var processor = new MissionCommandProcessor(new DirectExpertRunner(model));
        var waiting = await ProcessAsync(processor, start, null, bus);
        var paused = Assert.Single(bus.Facts, fact => fact.Kind == ConversationEventKind.MissionHandsRequested);

        await ProcessAsync(processor, bus.Resume(start, paused, toolContent, isError), waiting, bus);

        Assert.Equal(3, model.Requests.Count);
        var resumed = model.Requests[1];
        Assert.Equal(ChatRole.Tool, resumed[^1].Role);
        var call = Assert.IsType<FunctionCallContent>(Assert.Single(resumed[^2].Contents));
        var acknowledgement = Assert.IsType<FunctionResultContent>(Assert.Single(resumed[^1].Contents));
        Assert.Equal(paused.MissionHandsRequest!.ProviderToolCallId, call.CallId);
        Assert.Equal(call.CallId, acknowledgement.CallId);
        Assert.Equal(expectedAcknowledgement, acknowledgement.Result);

        var next = model.Requests[2];
        Assert.Equal([ChatRole.System, ChatRole.User], next.Select(message => message.Role));
        Assert.Equal(resumedReply, next[1].Text);
        Assert.Equal(ConversationRunStatus.Completed, bus.Facts[^1].RunStatus);
    }

    [Fact]
    public async Task Redelivery_after_provider_boundary_is_interrupted_without_runner_replay()
    {
        var bus = new FakeConversationBus();
        var command = bus.Start(Launch(Package()));
        var state = new WorkerSessionState(command.CommandId, command.RunId, WorkerSessionPhase.ExecutingProvider, 0, null, Package().PackageHash);
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner());

        var final = await ProcessAsync(processor, command, state, bus);

        Assert.Equal(WorkerSessionPhase.Terminal, final.Phase);
        Assert.Equal(ConversationRunStatus.Interrupted, Assert.Single(bus.Facts).RunStatus);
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
        var (resume, waiting, bus) = await PauseAsync("engine-a");
        var before = bus.Facts.Count;
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner(), engineVersion: "engine-b");

        var final = await ProcessAsync(processor, resume, waiting, bus);

        AssertExplicitFailure(final, bus, before, "paused under engine engine-a, resumed on engine-b");
    }

    [Fact]
    public async Task Resume_with_a_changed_mission_package_fails_explicitly_without_running_the_mission()
    {
        var (resume, waiting, bus) = await PauseAsync("engine-a");
        var changed = Package(agent: true, prompt: "{{task}} changed");
        var mismatched = resume with { Launch = resume.Launch! with { Package = changed } };
        var before = bus.Facts.Count;
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner(), engineVersion: "engine-a");

        var final = await ProcessAsync(processor, mismatched, waiting, bus);

        AssertExplicitFailure(final, bus, before, $"resumed with {changed.PackageHash}");
    }

    [Fact]
    public async Task Resume_with_a_corrupt_continuation_fails_explicitly_with_Cores_reason()
    {
        var (resume, waiting, bus) = await PauseAsync("engine-a");
        var corrupt = resume with
        {
            OpaqueContinuation = bus.AddCommandBody(resume.CommandId, ConversationBodyFields.Continuation, "{\"not\":\"a checkpoint\"}"),
        };
        var before = bus.Facts.Count;
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner(), engineVersion: "engine-a");

        var final = await ProcessAsync(processor, corrupt, waiting, bus);

        AssertExplicitFailure(final, bus, before, "Continuation rejected (InvalidContinuation)");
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
        var (resume, waiting, bus) = await PauseAsync("engine-a");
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
        var before = bus.Facts.Count;
        var processor = new MissionCommandProcessor(new ThrowingExpertRunner(), engineVersion: "engine-a");

        var final = await ProcessAsync(processor, command, session, bus);

        AssertExplicitFailure(final, bus, before, "Continuation rejected");
    }

    internal static Task<WorkerSessionState> ProcessAsync(MissionCommandProcessor processor, ConversationCommand command,
        WorkerSessionState? session, FakeConversationBus bus, Func<WorkerSessionState, Task>? save = null) =>
        processor.ProcessAsync(command, "dev", session, (state, _) => save?.Invoke(state) ?? Task.CompletedTask,
            bus, bus.ReadAsync, CancellationToken.None);

    internal static DurableMissionLaunch Launch(DurableMissionPackage package, MissionHandsProfile profile = MissionHandsProfile.NoHands) =>
        new(Guid.NewGuid(), 1, "sha256:definition", "definition", profile, package);

    internal static FakeExpertRunner RequestingReadRunner() => new((_, context) =>
    {
        context["tool_calls"] = (IReadOnlyList<FunctionCallContent>)[new FunctionCallContent("provider-call", "Read",
            new Dictionary<string, object?> { ["file_path"] = "notes.txt" })];
        return new StepEnvelope("requesting read");
    });

    // Starts an agent mission on the given engine build and returns the matching resume command,
    // the saved waiting session, and the bus holding what the runner sent.
    private static async Task<(ConversationCommand Resume, WorkerSessionState Waiting, FakeConversationBus Bus)> PauseAsync(
        string engineVersion)
    {
        var bus = new FakeConversationBus();
        var start = bus.Start(Launch(Package(agent: true), MissionHandsProfile.ProjectWorkspace));
        var processor = new MissionCommandProcessor(RequestingReadRunner(), engineVersion);
        var waiting = await ProcessAsync(processor, start, null, bus);
        var paused = Assert.Single(bus.Facts, p => p.Kind == ConversationEventKind.MissionHandsRequested);
        return (bus.Resume(start, paused, "file contents"), waiting, bus);
    }

    private static void AssertExplicitFailure(WorkerSessionState final, FakeConversationBus bus, int before, string reason)
    {
        var published = bus.Facts.Skip(before).ToList();
        Assert.Equal(WorkerSessionPhase.Terminal, final.Phase);
        var error = Assert.Single(published, progress => progress.Kind == ConversationEventKind.Error);
        Assert.Contains(reason, bus.Text(error.Reason), StringComparison.Ordinal);
        Assert.Contains("retry the turn", bus.Text(error.Reason), StringComparison.Ordinal);
        Assert.Equal(ConversationRunStatus.Failed, published[^1].RunStatus);
    }

    internal static DurableMissionPackage Package(bool agent = false, string prompt = "{{task}}", string? profile = null,
        bool followUp = false, MissionModelSelection? selection = null)
    {
        var mission = "mission Durable(task) = {\n    Researcher" + (profile is null ? "" : $" using {profile}")
            + (followUp ? " -> Writer" : "") + "\n}\n";
        var expert = "---\nname: Researcher\nkind: llm\ninput: task\noutput: answer\n" + (agent ? "role: agent\n" : "") + "---\n" + prompt;
        List<DurableResolvedExpert> experts = [new("Researcher", "inline", "experts/Researcher/expert.md", Hash(expert), expert)];
        if (followUp)
        {
            const string writer = "---\nname: Writer\nkind: llm\ninput: answer\noutput: summary\n---\nSummarize the researcher's answer.";
            experts.Add(new("Writer", "inline", "experts/Writer/expert.md", Hash(writer), writer));
        }
        var input = new DurableMissionPackageInput(1, "", mission, "Durable", "task", experts.Select(entry =>
            new DurableResolvedExpertInput(entry.Name, entry.LockSource, entry.LockPath, entry.LockHash, entry.ExpertMarkdown)).ToArray())
        {
            Selection = selection is null ? null : new(selection.Provider, selection.Model),
        };
        return new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(input), mission, "Durable", "task", experts.ToArray())
        {
            Selection = selection,
        };
    }

    private static DurableMissionPackage ParallelOutputPackage(int files)
    {
        const string mission = "mission Durable(task) = { parallel { Left Right } }";
        var experts = new[] { "Left", "Right" }.Select((name, index) =>
        {
            var other = name == "Left" ? "Right" : "Left";
            var script = $"import json,os,sys,time; i=json.load(sys.stdin); b=i['task']; " +
                $"[open(os.path.join(os.environ['FORGE_OUTPUT_DIR'],'result'+str(n)+'.bin'),'wb').write(bytes([{index + 1}])) for n in range({files})]; " +
                $"open(os.path.join(b,'{name}'),'w').close(); until=time.monotonic()+5\n" +
                $"while not os.path.exists(os.path.join(b,'{other}')):\n if time.monotonic()>until: raise RuntimeError('Sibling did not execute concurrently')\n time.sleep(0.01)\n" +
                $"print(json.dumps({{'value':'{name}'}}))";
            var markdown = $"---\nname: {name}\nkind: exec\ninput: task\noutput: {name.ToLowerInvariant()}\ninputKeys:\n  - task: string\noutputKeys:\n  - value: string\ncommand: python3\nargs: " +
                JsonSerializer.Serialize(new[] { "-c", script }) + "\n---\nProduce binary output.";
            return new DurableResolvedExpert(name, "inline", $"experts/{name}/expert.md", Hash(markdown), markdown);
        }).ToArray();
        var input = new DurableMissionPackageInput(1, "", mission, "Durable", "task", experts.Select(expert =>
            new DurableResolvedExpertInput(expert.Name, expert.LockSource, expert.LockPath, expert.LockHash, expert.ExpertMarkdown)).ToArray());
        return new(1, DurableMissionPackageValidator.ComputeHash(input), mission, "Durable", "task", experts);
    }

    private static string Hash(string value) => "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
