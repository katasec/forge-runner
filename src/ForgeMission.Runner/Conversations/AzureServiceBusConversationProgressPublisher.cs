using System.Text.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.Runner.Conversations;

public sealed class AzureServiceBusConversationProgressPublisher(ServiceBusSender sender) : IConversationProgressPublisher
{
    private const string TenantProperty = "tenant_id";

    /// <summary>One send per chunk, in order: a chunk is up to 192 KiB and a Service Bus Standard
    /// message (and batch) is capped at 256 KB, so chunks cannot share a send.</summary>
    public async Task PublishBodyAsync(Guid conversationId, ConversationBody body, string tenantId, CancellationToken ct)
    {
        foreach (var chunk in ConversationBodies.Chunks(body))
            await sender.SendMessageAsync(ChunkMessage(conversationId, tenantId, body.Reference, chunk), ct);
    }

    public Task PublishAsync(ConversationProgress progress, string tenantId, CancellationToken ct) =>
        sender.SendMessageAsync(FactMessage(progress, tenantId), ct);

    /// <summary>A body chunk (B6): raw bytes, the chunk properties, and a deterministic
    /// <c>MessageId</c> so a resend is dropped by duplicate detection.</summary>
    internal static ServiceBusMessage ChunkMessage(Guid conversationId, string tenantId, ConversationBodyReference body, ConversationBodyChunk chunk)
    {
        var message = new ServiceBusMessage(chunk.Bytes)
        {
            MessageId = chunk.MessageId.ToString("N"),
            SessionId = conversationId.ToString("N"),
            ContentType = "application/octet-stream",
        };
        message.ApplicationProperties[TenantProperty] = tenantId;
        message.ApplicationProperties[ConversationBodyChunkProperties.MessageKind] = ConversationBodyChunkProperties.BodyChunk;
        message.ApplicationProperties[ConversationBodyChunkProperties.BodyId] = body.BodyId.ToString("N");
        message.ApplicationProperties[ConversationBodyChunkProperties.ChunkIndex] = chunk.Index;
        message.ApplicationProperties[ConversationBodyChunkProperties.ChunkCount] = chunk.Count;
        message.ApplicationProperties[ConversationBodyChunkProperties.BodyBytes] = body.Utf8Bytes;
        message.ApplicationProperties[ConversationBodyChunkProperties.BodySha256] = body.Sha256;
        return message;
    }

    internal static ServiceBusMessage FactMessage(ConversationProgress progress, string tenantId)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(progress, ConversationContractsJsonContext.Default.ConversationProgress);
        var message = new ServiceBusMessage(body)
        {
            MessageId = progress.EventId.ToString("N"),
            SessionId = progress.ConversationId.ToString("N"),
            ContentType = "application/json",
        };
        message.ApplicationProperties[TenantProperty] = tenantId;
        return message;
    }
}
