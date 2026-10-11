using ForgeMission.Conversations.Contracts;

namespace ForgeMission.Runner.Conversations;

/// <summary>The only conversation-progress sender in the system. A plain Worker-internal service —
/// <paramref name="tenantId"/> is always the value preserved from the mission-command message that
/// triggered this fact, never re-derived.</summary>
public interface IConversationProgressPublisher
{
    /// <summary>Sends every chunk of <paramref name="body"/>, in index order, in the conversation's
    /// session (Phase 54 Task 8). Callers send a fact's bodies before the fact.</summary>
    Task PublishBodyAsync(Guid conversationId, ConversationBody body, string tenantId, CancellationToken ct);

    Task PublishContentChunkAsync(MissionContentChunkEnvelope chunk, string tenantId, CancellationToken ct);

    Task PublishAsync(ConversationProgress progress, string tenantId, CancellationToken ct);
}
