using System.Text.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.Runner.Contracts;

namespace ForgeMission.Runner.Settlement;

/// <summary>
/// Sends settlements to <c>private-run-settlement</c>. The message id is the settlement's
/// idempotency token, so the queue's duplicate detection drops a resend and Billing's ledger
/// token makes any later redelivery a no-op.
/// </summary>
internal sealed class ServiceBusRunSettlementPublisher(ServiceBusSender sender) : IRunSettlementPublisher
{
    public Task PublishAsync(RunSettlement settlement, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(settlement, RunContractsContext.Default.RunSettlement);
        var message = new ServiceBusMessage(body)
        {
            MessageId = RunSettlement.IdempotencyToken(settlement.RunId, settlement.Segment),
            ContentType = "application/json",
        };
        return sender.SendMessageAsync(message, ct);
    }
}
