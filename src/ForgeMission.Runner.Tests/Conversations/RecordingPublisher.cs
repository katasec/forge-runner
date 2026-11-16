using ForgeMission.Runner.Contracts;
using ForgeMission.Runner.Settlement;

namespace ForgeMission.Runner.Tests.Conversations;

internal sealed class RecordingPublisher : IRunSettlementPublisher
{
    public bool Fail { get; init; }
    public int Attempts { get; private set; }
    public List<RunSettlement> Sent { get; } = [];

    public Task PublishAsync(RunSettlement settlement, CancellationToken ct)
    {
        Attempts++;
        if (Fail)
            throw new InvalidOperationException("Simulated Service Bus send failure.");
        Sent.Add(settlement);
        return Task.CompletedTask;
    }
}
