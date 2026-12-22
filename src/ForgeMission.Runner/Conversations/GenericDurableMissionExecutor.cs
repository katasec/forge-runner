using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using ForgeMission.Core.Tools;
using Microsoft.Extensions.AI;

namespace ForgeMission.Runner.Conversations;

/// <summary>Executes one admitted immutable package through Core. It owns no package registry: the
/// runner is bound to the package's reachable provider profile. Hosted LLM steps may stream,
/// while client inference pauses for a reply. Both carry earlier turns on start and resume.</summary>
internal sealed class GenericDurableMissionExecutor(IReadOnlyDictionary<string, IExpertRunner> runners)
{
    public async Task<MissionResult> RunAsync(
        ValidatedDurableMissionPackage package,
        IReadOnlyDictionary<string, string> inputs,
        PipelineExecutionWorkspace? workspace,
        ChatHistory history,
        MissionHandsProfile profile,
        Func<PipelineTraceEvent, CancellationToken, Task> trace,
        CancellationToken ct)
    {
        var runner = new PipelineRunner(runners);
        BindExpertDirectories(package, workspace);
        return await runner.RunAsync(package.Ast, package.Experts,
            Options(package, profile, history, workspace, trace, inputs), ct);
    }

    public async Task<MissionResult> ResumeAsync(ValidatedDurableMissionPackage package, MissionHandsProfile profile,
        ChatHistory history, PipelineExecutionWorkspace? workspace, string continuation, string providerToolCallId, string? toolContent, bool toolFailed,
        Func<PipelineTraceEvent, CancellationToken, Task> trace, CancellationToken ct)
    {
        var runner = new PipelineRunner(runners);
        BindExpertDirectories(package, workspace);
        return await runner.ResumeAsync(package.Ast, package.Experts, new PipelineResumeRequest(
            new PipelineContinuation(1, continuation), new PipelineToolResult(providerToolCallId,
                toolFailed ? PipelineToolResultStatus.Failed : PipelineToolResultStatus.Succeeded, toolContent)),
            Options(package, profile, history, workspace, trace), ct);
    }

    private static PipelineRunOptions Options(ValidatedDurableMissionPackage package, MissionHandsProfile profile,
        ChatHistory history, PipelineExecutionWorkspace? workspace, Func<PipelineTraceEvent, CancellationToken, Task> trace,
        IReadOnlyDictionary<string, string>? inputs = null)
    {
        var client = DurableModelSelection.IsClientProvider(package.Input.Selection?.Provider);
        if (client && profile != MissionHandsProfile.NoHands)
            throw new InvalidOperationException("Client inference requires the NoHands profile.");

        return new PipelineRunOptions(package.Input.RootMissionName, inputs, OnTrace: trace, RootTools: RootTools(profile))
        {
            ClientInference = client,
            StreamLlmDeltas = !client,
            ChatHistory = history,
            ExecutionWorkspace = workspace,
        };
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
        if (package.Selection is { } selection && !DurableModelSelection.IsClientProvider(selection.Provider) && !selection.IsSupported())
        {
            reason = "The selected provider and model are not supported for hosted execution.";
            return false;
        }
        if (package.ResolvedExperts is null || package.ResolvedExperts.Any(expert => expert is null))
        {
            reason = "The durable package is missing resolved expert content.";
            return false;
        }

        var input = new DurableMissionPackageInput(
            package.FormatVersion, package.PackageHash, package.MissionSource, package.RootMissionName,
            package.RootInputName, package.ResolvedExperts.Select(expert => new DurableResolvedExpertInput(
                expert.Name, expert.LockSource, expert.LockPath, expert.LockHash, expert.ExpertMarkdown)).ToArray(),
            package.Assets?.Select(asset => asset is null ? null! : new DurableMissionAssetInput(
                asset.Path, asset.ContentType, asset.Bytes, asset.Sha256)).ToArray())
        {
            Selection = package.Selection is { } pinned ? new(pinned.Provider, pinned.Model) : null,
        };
        if (!DurableMissionPackageValidator.TryValidate(input, out validated, out reason)) return false;
        if (validated!.ProviderProfileNames.Count <= 1) return true;

        validated = null;
        reason = "Hosted execution requires at most one reachable LLM provider profile.";
        return false;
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
