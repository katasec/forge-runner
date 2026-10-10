using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using ForgeMission.Core.Tools;
using Microsoft.Extensions.AI;

namespace ForgeMission.Runner.Conversations;

/// <summary>Executes one admitted immutable package through Core. It owns no package registry: the
/// runners are this deployment's provider profiles, keyed by the names Core lets a durable step
/// select (<c>default</c> and the existing deployment's <c>anthropic</c> binding). Every run
/// streams its tool-free, non-judge llm steps as live deltas (Phase 53.8), and carries the chat's
/// earlier turns (Phase 58) on both a start and a resume: Core never checkpoints them.</summary>
internal sealed class GenericDurableMissionExecutor(IReadOnlyDictionary<string, IExpertRunner> runners)
{
    public async Task<MissionResult> RunAsync(
        DurableMissionPackage package,
        IReadOnlyDictionary<string, string> inputs,
        PipelineExecutionWorkspace? workspace,
        ChatHistory history,
        MissionHandsProfile profile,
        Func<PipelineTraceEvent, CancellationToken, Task> trace,
        CancellationToken ct)
    {
        if (!TryPackage(package, out var validated, out var reason))
            return new MissionResult(string.Empty, string.Empty, MissionStatus.Fail, reason);

        var runner = new PipelineRunner(runners);
        BindExpertDirectories(validated!, workspace);
        return await runner.RunAsync(validated!.Ast, validated.Experts, new PipelineRunOptions(
            validated.Input.RootMissionName,
            inputs,
            OnTrace: trace, RootTools: RootTools(profile)) { StreamLlmDeltas = true, ChatHistory = history, ExecutionWorkspace = workspace }, ct);
    }

    public async Task<MissionResult> ResumeAsync(DurableMissionPackage package, MissionHandsProfile profile,
        ChatHistory history, PipelineExecutionWorkspace? workspace, string continuation, string providerToolCallId, string toolContent, bool toolFailed,
        Func<PipelineTraceEvent, CancellationToken, Task> trace, CancellationToken ct)
    {
        if (!TryPackage(package, out var validated, out var reason))
            return new MissionResult(string.Empty, string.Empty, MissionStatus.Fail, reason);
        var runner = new PipelineRunner(runners);
        BindExpertDirectories(validated!, workspace);
        return await runner.ResumeAsync(validated!.Ast, validated.Experts, new PipelineResumeRequest(
            new PipelineContinuation(1, continuation), new PipelineToolResult(providerToolCallId,
                toolFailed ? PipelineToolResultStatus.Failed : PipelineToolResultStatus.Succeeded, toolContent)),
            new PipelineRunOptions(validated.Input.RootMissionName, OnTrace: trace, RootTools: RootTools(profile))
                { StreamLlmDeltas = true, ChatHistory = history, ExecutionWorkspace = workspace }, ct);
    }

    internal static bool TryPackage(DurableMissionPackage? package,
        out ValidatedDurableMissionPackage? validated, out string? reason)
    {
        validated = null;
        reason = null;
        if (package is null)
        {
            reason = "A generic durable execution requires an immutable package.";
            return false;
        }
        return DurableMissionPackageValidator.TryValidate(new DurableMissionPackageInput(
            package.FormatVersion, package.PackageHash, package.MissionSource, package.RootMissionName,
            package.RootInputName, package.ResolvedExperts.Select(expert => new DurableResolvedExpertInput(
                expert.Name, expert.LockSource, expert.LockPath, expert.LockHash, expert.ExpertMarkdown)).ToArray(),
            package.Assets?.Select(asset => asset is null ? null! : new DurableMissionAssetInput(
                asset.Path, asset.ContentType, asset.Bytes, asset.Sha256, asset.Executable)).ToArray()),
            out validated, out reason);
    }

    internal static IList<AITool>? RootTools(MissionHandsProfile profile) => profile switch
    {
        MissionHandsProfile.ProjectWorkspace =>
            [AgentToolDeclarations.Read, AgentToolDeclarations.Write, AgentToolDeclarations.Edit],
        MissionHandsProfile.ProjectWorkspaceAndTerminal =>
            [AgentToolDeclarations.Read, AgentToolDeclarations.Write, AgentToolDeclarations.Edit, AgentToolDeclarations.Bash],
        _ => null,
    };

    private static void BindExpertDirectories(ValidatedDurableMissionPackage package, PipelineExecutionWorkspace? workspace)
    {
        if (workspace is null) return;
        foreach (var name in package.Experts.Keys.ToArray())
            package.Experts[name] = package.Experts[name] with
                { ExpertDirectory = Path.Combine(workspace.RootDirectory, "experts", name) };
    }

}
