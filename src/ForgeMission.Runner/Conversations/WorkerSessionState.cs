using System.Text.Json.Serialization;

namespace ForgeMission.Runner.Conversations;

/// <summary>Durable recovery state only.  It records the execution boundary and one outbox fact,
/// never a provider transcript, credential, project root, capability handle, or body: the outbox
/// fact carries body references only (Phase 54 Task 8), so this stays far under the 256 KB
/// session-state cap.</summary>
public enum WorkerSessionPhase
{
    ExecutingProvider,
    WaitingForHands,
    Terminal,
}

public sealed record WorkerSessionState(
    Guid CurrentCommandId,
    Guid? RunId,
    WorkerSessionPhase Phase,
    int NextProgressOrdinal,
    string? PendingProgressJson,
    string? PackageHash = null,
    // The runner build a continuation was saved under (R3); a resume on another build fails.
    string? EngineVersion = null);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WorkerSessionState))]
internal partial class WorkerSessionStateJsonContext : JsonSerializerContext;
