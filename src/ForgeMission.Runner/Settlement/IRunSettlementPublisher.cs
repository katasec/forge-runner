using ForgeMission.Runner.Contracts;

namespace ForgeMission.Runner.Settlement;

/// <summary>Sends one <see cref="RunSettlement"/> to Billing's financial queue.</summary>
public interface IRunSettlementPublisher
{
    Task PublishAsync(RunSettlement settlement, CancellationToken ct);
}
