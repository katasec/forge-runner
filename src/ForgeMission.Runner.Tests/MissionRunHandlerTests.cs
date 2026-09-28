using System.Runtime.CompilerServices;
using ForgeMission.Core.Experts;
using ForgeMission.Core.Runtime;
using ForgeMission.Runner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeMission.Runner.Tests;

public sealed class MissionRunHandlerTests : IDisposable
{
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

    private static MissionRunHandler NewHandler(RunnerRegistry registry, ScriptedExpertRunner runner) => new(
        registry,
        new EmptyArtifactStore(),
        NullLogger<MissionRunHandler>.Instance,
        (_, _) => runner);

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
