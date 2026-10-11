using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ForgeMission.Core.Adapters;
using ForgeMission.Core.Runtime;
using ForgeMission.Parser;
using ForgeMission.Runner.Contracts;
using ForgeMission.Runner.Settlement;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Runner.Conversations;
using System.Collections.Concurrent;

namespace ForgeMission.Runner;

/// <summary>
/// Executes a mission run for one <see cref="RunRequest"/> and shapes the result into a
/// <see cref="RunResponse"/>. This is the extracted core of ForgeUI's old <c>MissionService</c>:
/// terminal-result projection and trust logic, now running container-side and emitting cost signals.
/// Stateless one-shot: no history, no tool declarations, no pause — tool loops are durable-only. — one instance is fine for the whole (concurrent) process; per-run state lives in
/// locals and a per-run <see cref="UsageAccumulator"/>.
/// </summary>
internal sealed class MissionRunHandler(
    RunnerRegistry registry,
    IRunnerArtifactStore artifacts,
    RunSettlementReporter settlement,
    ILogger<MissionRunHandler> logger,
    Func<RunnerMission, UsageAccumulator, IExpertRunner>? runnerFactory = null)
{
    /// <summary>Emit a keep-alive if no step-progress event has flowed for this long, so the long
    /// kind:search step (~40s of server-side silence) can't be reaped by an idle timeout (41.7).</summary>
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);

    /// <summary>Buffered run (Phase 39.1) — the non-interactive contract behind <c>POST /run</c>.
    /// Runs to completion, then returns result + trace + cost. Unchanged for the CLI.</summary>
    public Task<RunResponse?> RunAsync(RunRequest request, CancellationToken ct)
        => ExecuteAsync(request, onProgress: null, ct);

    /// <summary>
    /// Streaming run (Phase 41.7) — the interactive contract behind <c>POST /run/stream</c>. Yields
    /// <c>progress</c> events as steps begin and <c>heartbeat</c> events across quiet gaps, then a
    /// terminal <c>result</c> (or <c>error</c>). The run executes on a background task writing into a
    /// channel; this reader forwards events and injects a heartbeat whenever the channel goes quiet.
    /// </summary>
    public async IAsyncEnumerable<RunStreamEvent> RunStreamAsync(
        RunRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<RunStreamEvent>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

        _ = Task.Run(() => DrainRunIntoChannel(request, channel.Writer, ct), ct);

        var reader = channel.Reader;
        while (true)
        {
            var ready  = reader.WaitToReadAsync(ct).AsTask();
            var winner = await Task.WhenAny(ready, Task.Delay(HeartbeatInterval, ct)).ConfigureAwait(false);
            if (winner != ready)
            {
                yield return new RunStreamEvent("heartbeat");   // quiet gap → keep the connection warm
                continue;
            }
            if (!await ready.ConfigureAwait(false))
                break;                                          // channel completed and drained
            while (reader.TryRead(out var evt))
                yield return evt;
        }
    }

    // Run the mission, mapping each step-start to a progress event and the outcome to a terminal event.
    // Any failure becomes a single `error` event so the reader always terminates cleanly.
    private async Task DrainRunIntoChannel(
        RunRequest request, ChannelWriter<RunStreamEvent> writer, CancellationToken ct)
    {
        try
        {
            var response = await ExecuteAsync(
                request,
                onProgress: p => writer.TryWrite(new RunStreamEvent("progress", Progress: p)),
                ct);

            writer.TryWrite(response is null
                ? new RunStreamEvent("error", Error: $"Unknown mission '{request.MissionLabel}'.")
                : new RunStreamEvent("result", Result: response));
        }
        catch (Exception ex)
        {
            // Previously swallowed silently into the event, with no server-side trace at all —
            // diagnosability gap discovered live (2026-08-07). Full exception incl. stack trace,
            // never just ex.Message, so a genuine server-side bug is actually debuggable.
            logger.LogError(ex, "Run failed for mission '{MissionLabel}'", request.MissionLabel);
            writer.TryWrite(new RunStreamEvent("error", Error: ex.Message));
        }
        finally
        {
            writer.Complete();
        }
    }

    private async Task<RunResponse?> ExecuteAsync(
        RunRequest request, Action<RunProgress>? onProgress, CancellationToken ct)
    {
        if (!registry.TryGet(request.MissionLabel, out var mission))
        {
            logger.LogWarning("Unknown mission label '{MissionLabel}'", request.MissionLabel);
            return null; // → 404 at the endpoint
        }

        // Per-run policy hook (39.1). All built-ins run under the trusted policy; enforcement of the
        // restricted policy (deny exec/http, restricted egress) lands in 39.5 with custom missions.
        RunPolicyGate.EnsureAllowed(mission, request.Policy);

        using var workspace = await RunWorkspace.CreateAsync(request.InputArtifacts, artifacts, ct);

        // Mission-level span: non-sensitive attributes (ref, provider, model) so a trace ties the
        // gen_ai.* + outbound-HTTP child spans to which @-agent ran. No API key is ever tagged.
        using var runSpan = RunnerTelemetry.Source.StartActivity("mission.run");
        runSpan?.SetTag("forge.mission.ref", request.MissionLabel);
        runSpan?.SetTag("forge.provider", mission.Profile?.Provider);
        runSpan?.SetTag("gen_ai.request.model", mission.Profile?.Model);

        var accumulator = new UsageAccumulator();
        var runner = runnerFactory?.Invoke(mission, accumulator) ?? BuildRunner(mission, accumulator, logger);

        var trace = new List<RunTraceStep>();

        var decl = mission.Ast.Declarations.OfType<MissionDeclaration>().First();
        var vars = BuildVars(request, decl, workspace);
        var options = new PipelineRunOptions(
            decl.Name,
            vars,
            // Sub-search narration from the kind:search step (41.7 Task 2) — Grok's per-query loop.
            // Unchanged by Task 3 — Scout's own synchronous IProgress callback, not a trace fact.
            OnSearchProgress: sp => onProgress?.Invoke(
                new RunProgress("WebSearch", sp.Kind, sp.Detail, sp.ResultCount)),
            // Awaited pipeline trace sink (Phase 43.16 Task 3), replacing the removed
            // OnStepStart/OnStepComplete callbacks. Deltas/tool-request facts are ignored here —
            // they are for the durable Worker path (Task 5), not this buffered/streaming Runner
            // trace. The buffered trace list is locked because parallel steps can call this
            // concurrently.
            OnTrace: (evt, _) =>
            {
                switch (evt)
                {
                    case PipelineStepStarted started:
                        onProgress?.Invoke(new RunProgress(started.ExpertName, started.ExpertKind));
                        break;
                    case PipelineStepCompleted completed:
                        lock (trace)
                        {
                            trace.Add(new RunTraceStep(
                                completed.ExpertName, completed.Envelope.Status, completed.Envelope.Text,
                                completed.Envelope.Reason, completed.Attempt));
                        }
                        break;
                }
                return Task.CompletedTask;
            });

        // kind:search backend is owned by this host's XAI API-key environment configuration.
        var stopwatch = Stopwatch.StartNew();
        var result    = await new PipelineRunner(runner, webSearch: RunnerWebSearch.Build())
            .RunAsync(mission.Ast, mission.Experts, options, ct);
        stopwatch.Stop();

        // A one-shot run declares no tools, so it never pauses: the pipeline result is terminal.
        var verified  = result.Status == MissionStatus.Pass;
        var agentText = BuildAgentText(trace, result);

        var usage = new RunUsage(
            InputTokens:    accumulator.InputTokens,
            OutputTokens:   accumulator.OutputTokens,
            ComputeSeconds: stopwatch.Elapsed.TotalSeconds,
            Model:          mission.Profile?.Model);

        // One-shot run = one segment "0". Settled before artifact collection so a copy failure
        // cannot skip the debit for provider tokens already spent.
        await settlement.SettleAsync(
            request.MemberId, request.RunId ?? Guid.NewGuid().ToString("N"), "0", request.MissionLabel, usage);

        var outputs = await workspace.CollectOutputsAsync(artifacts, ct);

        logger.LogInformation(
            "Ran '{MissionLabel}' [{Policy}] — verified={Verified} steps={Steps} in {Tokens}+{Out} tok / {Secs:F2}s",
            request.MissionLabel, request.Policy, verified, trace.Count,
            usage.InputTokens, usage.OutputTokens, usage.ComputeSeconds);

        return new RunResponse(
            AgentText:  agentText,
            Verified:   verified,
            StepCount:  trace.Count,
            RetryCount: result.Attempts - 1,
            Trace:      trace,
            Usage:      usage,
            OutputArtifacts: outputs);
    }

    // Fresh usage-tracked runner per request → isolated token counts under concurrency.
    private static IExpertRunner BuildRunner(RunnerMission mission, UsageAccumulator accumulator, ILogger logger)
        => RunnerExpertRunnerFactory.Build(mission.Profile, accumulator, logger);

    private static Dictionary<string, string> BuildVars(
        RunRequest request,
        MissionDeclaration decl,
        RunWorkspace workspace)
    {
        var paramName = decl.Params.FirstOrDefault() ?? "goal";
        var vars = new Dictionary<string, string>(StringComparer.Ordinal) { [paramName] = request.Goal };
        if (request.Vars is not null)
            foreach (var (k, v) in request.Vars)
                vars[k] = v;
        foreach (var (k, v) in workspace.ContextVars)
            vars[k] = v;
        if (vars.TryGetValue("mode", out var mode))
            vars["FORGE_MODE"] = mode;
        return vars;
    }

    private static string BuildAgentText(List<RunTraceStep> trace, MissionResult result)
    {
        if (result.Status == MissionStatus.Pass)
            return result.Text;

        var lastFailReason = trace.LastOrDefault(e => e.Status == "fail")?.Reason;
        if (string.IsNullOrWhiteSpace(lastFailReason))
        {
            return "Could not verify this answer after multiple attempts.";
        }

        return $"Could not verify: {lastFailReason}";
    }
}

internal sealed class RunWorkspace : IDisposable
{
    private RunWorkspace(string root, Dictionary<string, string> contextVars)
    {
        Root = root;
        ContextVars = contextVars;
    }

    public string Root { get; }
    public Dictionary<string, string> ContextVars { get; }
    public PipelineExecutionWorkspace? ExecutionWorkspace { get; private init; }
    private int _outputCount;
    private long _outputBytes;

    public static async Task<RunWorkspace> CreateAsync(MissionNamedInputs inputs, ValidatedDurableMissionPackage package,
        Func<MissionContentReference, CancellationToken, Task<byte[]>> readContentAsync, CancellationToken ct)
    {
        var root = Path.Combine(Path.GetTempPath(), "forge-run", Guid.NewGuid().ToString("N"));
        var registry = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var workspace = new RunWorkspace(root, new(inputs.Strings, StringComparer.Ordinal))
            { ExecutionWorkspace = new PipelineExecutionWorkspace(root, registry) };
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "inputs"));
            Directory.CreateDirectory(Path.Combine(root, "outputs"));
            await StagePackageAsync(package, root, ct);
            foreach (var (name, reference) in inputs.Artifacts)
            {
                var extension = reference.ContentType switch
                { "image/png" => "png", "image/jpeg" => "jpg", "application/pdf" => "pdf", _ => "bin" };
                var relative = $"inputs/{name}/content.{extension}";
                var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                var bytes = await readContentAsync(reference, ct);
                if (bytes.LongLength != reference.ByteLength || ConversationBodies.Sha256Hex(bytes) != reference.Sha256)
                    throw new ConversationBodyReadException(ConversationBodyReadFailure.HashMismatch, "Input content does not match its reference.");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path, bytes, ct);
                workspace.ContextVars.Add(name, relative);
                if (!registry.TryAdd(relative, reference.Sha256))
                    throw new InvalidOperationException("Input content path is duplicated.");
            }
            return workspace;
        }
        catch { workspace.Dispose(); throw; }
    }

    public static async Task<RunWorkspace> CreateAsync(
        IReadOnlyList<RunArtifact>? inputArtifacts,
        IRunnerArtifactStore artifacts,
        CancellationToken ct)
    {
        var root = Path.Combine(Path.GetTempPath(), "forge-run", Guid.NewGuid().ToString("N"));
        var inputDir = Path.Combine(root, "inputs");
        var outputDir = Path.Combine(root, "outputs");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(outputDir);

        var vars = BaseVars(root, inputDir, outputDir);
        if (inputArtifacts is { Count: > 0 })
            await StageInputsAsync(inputArtifacts, artifacts, inputDir, vars, ct);

        return new RunWorkspace(root, vars);
    }

    public async Task<IReadOnlyList<RunArtifact>> CollectOutputsAsync(
        IRunnerArtifactStore artifacts,
        CancellationToken ct)
    {
        var outputDir = ContextVars["output_dir"];
        var outputs = new List<RunArtifact>();
        foreach (var file in Directory.EnumerateFiles(outputDir, "*", SearchOption.TopDirectoryOnly))
        {
            await using var stream = File.OpenRead(file);
            outputs.Add(await artifacts.SaveAsync(
                new RunArtifactWriteRequest(
                    Name: Path.GetFileName(file),
                    ContentType: ContentTypeFor(file),
                    Sha256: "",
                    Role: "output",
                    DeclaredSize: stream.Length),
                stream,
                ct));
        }
        return outputs;
    }

    public async Task<IReadOnlyList<(ConversationArtifactReference Artifact, byte[] Bytes)>> CollectStepOutputsAsync(
        Guid runId, string stepKey, int attempt, CancellationToken ct)
    {
        var directory = ExecutionWorkspace!.GetStepOutputDirectory(stepKey, attempt);
        var results = new List<(ConversationArtifactReference, byte[])>();
        if (!Directory.Exists(directory)) return results;
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(path);
            if (!IsRegularFile(info)) continue;
            if (_outputCount == 32 || info.Length > MissionContentLimits.MaxContentBytes - _outputBytes)
                throw new InvalidOperationException("Produced outputs exceed the 32-file or 100 MiB run limit.");
            var relative = Path.GetRelativePath(Root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (System.Text.Encoding.UTF8.GetByteCount(relative) > 256 || System.Text.Encoding.UTF8.GetByteCount(info.Name) > 128 ||
                info.Name.Any(c => c is '\\' or ':' || char.IsControl(c)))
                throw new InvalidOperationException("Produced output path is invalid.");
            await using var stream = File.OpenRead(path);
            var bytes = new byte[checked((int)info.Length)];
            await stream.ReadExactlyAsync(bytes, ct);
            if (stream.ReadByte() != -1) throw new IOException("Produced output changed while being collected.");
            var slot = "output/" + relative["outputs/".Length..];
            var content = new MissionContentReference(ConversationDeterministicIds.Body(runId, "mission-content/" + slot),
                bytes.LongLength, ConversationBodies.Sha256Hex(bytes), ContentTypeFor(path), MissionContentKind.Output);
            results.Add((new(content.ContentId.ToString("N"), content.ContentType, info.Name, content, relative), bytes));
            _outputCount++;
            _outputBytes += bytes.LongLength;
        }
        return results;
    }

    public void RegisterOutput(ConversationArtifactReference artifact) =>
        ((ConcurrentDictionary<string, string>)ExecutionWorkspace!.ArtifactPaths).AddOrUpdate(
            artifact.RelativePath!, artifact.Content!.Sha256, (_, previous) => previous == artifact.Content.Sha256
                ? previous : throw new InvalidOperationException("Produced output path has different content."));

    public void Dispose()
    {
        try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
        catch { /* best-effort scratch cleanup */ }
    }

    private static bool IsRegularFile(FileInfo info)
    {
        if (OperatingSystem.IsWindows())
            return (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
        if (LStat(info.FullName, out var status) != 0)
            throw new IOException("Could not inspect produced output file.", new System.ComponentModel.Win32Exception(
                System.Runtime.InteropServices.Marshal.GetLastPInvokeError()));
        var mode = OperatingSystem.IsMacOS() ? status.MacMode :
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64
                ? status.LinuxArm64Mode : status.LinuxX64Mode;
        return (mode & 0xf000) == 0x8000;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 256)]
    private struct NativeFileStatus
    {
        [System.Runtime.InteropServices.FieldOffset(4)] public ushort MacMode;
        [System.Runtime.InteropServices.FieldOffset(16)] public uint LinuxArm64Mode;
        [System.Runtime.InteropServices.FieldOffset(24)] public uint LinuxX64Mode;
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LStat(string path, out NativeFileStatus status);

    private static async Task StagePackageAsync(ValidatedDurableMissionPackage package, string root, CancellationToken ct)
    {
        foreach (var expert in package.Input.ResolvedExperts)
        {
            var directory = Path.Combine(root, "experts", expert.Name);
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "expert.md"), expert.ExpertMarkdown, ct);
        }
        foreach (var asset in package.Input.Assets ?? [])
        {
            var path = Path.Combine(root, asset.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, asset.Bytes, ct);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                    (asset.Executable ? UnixFileMode.UserExecute : 0));
        }
    }

    private static Dictionary<string, string> BaseVars(string root, string inputDir, string outputDir) => new(StringComparer.Ordinal)
    {
        ["work_dir"] = root,
        ["input_dir"] = inputDir,
        ["output_dir"] = outputDir,
        ["FORGE_WORK_DIR"] = root,
        ["FORGE_INPUT_DIR"] = inputDir,
        ["FORGE_OUTPUT_DIR"] = outputDir,
    };

    private static async Task StageInputsAsync(
        IReadOnlyList<RunArtifact> inputArtifacts,
        IRunnerArtifactStore artifacts,
        string inputDir,
        Dictionary<string, string> vars,
        CancellationToken ct)
    {
        for (var i = 0; i < inputArtifacts.Count; i++)
        {
            var artifact = inputArtifacts[i];
            await using var read = await artifacts.OpenAsync(artifact.Id, ct)
                ?? throw new InvalidOperationException($"Input artifact '{artifact.Id}' was not found in runner scratch.");

            var path = Path.Combine(inputDir, Path.GetFileName(artifact.Name));
            await using var file = File.Create(path);
            await read.Content.CopyToAsync(file, ct);

            vars[$"input_artifact_{i}"] = path;
            if (i == 0)
            {
                vars["source_file"] = path;
                vars["FORGE_SOURCE_FILE"] = path;
            }
        }
    }

    private static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".txt" => "text/plain",
        ".pdf" => "application/pdf",
        ".json" => "application/json",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        _ => "application/octet-stream",
    };
}

/// <summary>
/// The per-run trust boundary (decision 10). 39.1 only carries the attribute; the restricted policy
/// enforcement (custom missions limited to <c>llm</c>/<c>rule</c> kinds, no <c>exec</c>/<c>http</c>)
/// is implemented in 39.5. This gate is the single seam that will grow that logic.
/// </summary>
internal static class RunPolicyGate
{
    public static void EnsureAllowed(RunnerMission mission, string policy)
    {
        _ = mission;
        // 39.1: built-ins run trusted; anything unrecognised is treated as trusted too (no custom
        // missions exist yet). 39.5 tightens this to reject exec/http kinds under Restricted.
        if (policy is not (RunPolicy.Trusted or RunPolicy.Restricted))
            throw new ArgumentException($"Unknown run policy '{policy}'.", nameof(policy));
    }
}
