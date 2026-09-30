using Azure.Messaging.ServiceBus;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.Runner.Conversations;

/// <summary><paramref name="WasAddressable"/> false means the message classified as unaddressable
/// poison input — no publish call was made. True means both the Error and the RunStatus:Failed
/// fact were published via <see cref="IConversationProgressPublisher"/> (Phase 43.16 Task 8c).
/// </summary>
public sealed record ConversationCommandDeadLetterResult(
    bool WasAddressable,
    ConversationCommandUnaddressableCategory? DiscardCategory);

/// <summary>
/// SDK-independent handler for the <c>mission-command</c> queue's dead-letter sub-queue. A
/// dead-lettered command is delivery the main consumer could never settle. If it classifies as
/// addressable, this publishes a stable UUID-v5-derived <see cref="ConversationEventKind.Error"/>
/// fact (its reason body's chunk first) followed by <see cref="ConversationRunStatus.Failed"/> —
/// the Worker has no grain/Orleans access, so both facts go through the same
/// <see cref="IConversationProgressPublisher"/> the main path already uses; the Host's own consumer
/// durably records them. Unaddressable input publishes nothing (Phase 43.16 Task 8c).
/// </summary>
public sealed class ConversationCommandDeadLetterHandler(IConversationProgressPublisher publisher)
{
    public async Task<ConversationCommandDeadLetterResult> HandleAsync(ServiceBusReceivedMessage message, CancellationToken ct)
    {
        var classification = ConversationCommandMessageClassifier.Classify(message);
        if (classification is UnaddressableCommand unaddressable)
            return new ConversationCommandDeadLetterResult(false, unaddressable.Category);

        var addressable = (AddressableCommand)classification;
        var command = addressable.Command;

        // The reason is a body (Phase 54 Task 8): its chunk goes out before the Error fact.
        var error = ConversationFacts.Error(command, ConversationDeterministicIds.DeadLetter(command.CommandId, "command-error"),
            null, "Mission command delivery exhausted retries and was dead-lettered.");
        foreach (var body in error.Bodies)
            await publisher.PublishBodyAsync(command.ConversationId, body, addressable.TenantId, ct);
        await publisher.PublishAsync(error.Fact, addressable.TenantId, ct);

        var failed = ConversationFacts.RunStatus(command, ConversationDeterministicIds.DeadLetter(command.CommandId, "command-failed"),
            ConversationRunStatus.Failed);
        await publisher.PublishAsync(failed.Fact, addressable.TenantId, ct);

        return new ConversationCommandDeadLetterResult(true, null);
    }
}
