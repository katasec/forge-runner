using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using ForgeMission.Core.Tools;
using Microsoft.Extensions.AI;

namespace ForgeMission.Runner.Conversations;

/// <summary>Executes one admitted immutable package through Core. It owns no package registry: the
/// runners are this deployment's provider profiles, keyed by the names Core lets a durable step
/// select (<c>default</c> plus <see cref="DurableMissionPackageValidator.ProviderProfiles"/>). Every run
/// streams its tool-free, non-judge llm steps as live deltas (Phase 53.8), and carries the chat's
/// earlier turns (Phase 58) on both a start and a resume: Core never checkpoints them.</summary>
internal sealed class GenericDurableMissionExecutor(IReadOnlyDictionary<string, IExpertRunner> runners)
{
    public async Task<MissionResult> RunAsync(
        DurableMissionPackage package,
        string input,
        ChatHistory? history,
        MissionHandsProfile profile,
        Func<PipelineTraceEvent, CancellationToken, Task> trace,
        CancellationToken ct)
    {
        if (!TryPackage(package, out var validated, out var reason))
            return new MissionResult(string.Empty, string.Empty, MissionStatus.Fail, reason);

        var runner = new PipelineRunner(runners);
        return await runner.RunAsync(validated!.Ast, validated.Experts, new PipelineRunOptions(
            validated.Input.RootMissionName,
            new Dictionary<string, string>(StringComparer.Ordinal) { [validated.Input.RootInputName] = input },
            OnTrace: trace, RootTools: RootTools(profile)) { StreamLlmDeltas = true, ChatHistory = history }, ct);
    }

    public async Task<MissionResult> ResumeAsync(DurableMissionPackage package, MissionHandsProfile profile,
        ChatHistory? history, string continuation, string providerToolCallId, string toolContent, bool toolFailed,
        Func<PipelineTraceEvent, CancellationToken, Task> trace, CancellationToken ct)
    {
        if (!TryPackage(package, out var validated, out var reason))
            return new MissionResult(string.Empty, string.Empty, MissionStatus.Fail, reason);
        var runner = new PipelineRunner(runners);
        return await runner.ResumeAsync(validated!.Ast, validated.Experts, new PipelineResumeRequest(
            new PipelineContinuation(1, continuation), new PipelineToolResult(providerToolCallId,
                toolFailed ? PipelineToolResultStatus.Failed : PipelineToolResultStatus.Succeeded, toolContent)),
            new PipelineRunOptions(validated.Input.RootMissionName, OnTrace: trace, RootTools: RootTools(profile))
                { StreamLlmDeltas = true, ChatHistory = history }, ct);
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
                expert.Name, expert.LockSource, expert.LockPath, expert.LockHash, expert.ExpertMarkdown)).ToArray()),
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
}
