using ForgeMission.Runner.Contracts;

namespace ForgeMission.Runner.Settlement;

/// <summary>Used when this deployment has no settlement queue (local runs). A settlement that
/// reaches it is not sent, and the caller sees an explicit error log line.</summary>
internal sealed class DisabledRunSettlementPublisher : IRunSettlementPublisher
{
    public Task PublishAsync(RunSettlement settlement, CancellationToken ct) =>
        throw new InvalidOperationException("Settlement is disabled: no Settlement:FullyQualifiedNamespace is configured.");
}
