using System.Text.Json.Serialization;

namespace ForgeMission.Runner.Contracts;

/// <summary>
/// The settlement fact the runner sends to Billing's financial <c>private-run-settlement</c> queue
/// after every run segment (Phase 52.1). Billing prices <see cref="Usage"/> and debits
/// <see cref="MemberId"/> once per <see cref="IdempotencyToken"/>. The runner produces one segment
/// per durable command, so <see cref="Segment"/> is that command's id; a paused-then-resumed turn
/// settles once per command under the same <see cref="RunId"/>.
/// </summary>
public sealed record RunSettlement(
    Guid     MemberId,
    string   RunId,
    string   Segment,
    string   MissionRef,
    RunUsage Usage)
{
    /// <summary>The ledger idempotency key and Service Bus message id: <c>{RunId}:{Segment}</c>.</summary>
    public static string IdempotencyToken(string runId, string segment) => $"{runId}:{segment}";
}

/// <summary>Cost signals the runner emits for one segment and Billing prices. The meter is
/// <c>tokens + compute-seconds</c>; compute-seconds is wall-clock around the segment. <see cref="Model"/>
/// is the provider model the segment ran on (the runner reports it so Billing can price at that
/// model's rate); null/empty for exec-only missions with no LLM step.
/// <c>InputTokens</c> excludes the separately reported cache writes and reads.</summary>
public sealed record RunUsage(
    long    InputTokens,
    long    OutputTokens,
    double  ComputeSeconds,
    string? Model)
{
    public long CacheCreationInputTokens { get; init; }
    public long CacheReadInputTokens { get; init; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RunSettlement))]
public partial class RunContractsContext : JsonSerializerContext { }
