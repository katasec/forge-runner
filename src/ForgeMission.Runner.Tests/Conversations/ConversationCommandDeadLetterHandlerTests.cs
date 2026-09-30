using Azure.Messaging.ServiceBus;
using ForgeMission.Runner.Conversations;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.Runner.Tests.Conversations;

/// <summary>Phase 43.16 Task 8c: no prior dedicated test existed for the Worker's command DLQ
/// path — new coverage, not a re-confirmation.</summary>
public class ConversationCommandDeadLetterHandlerTests
{
    private static ServiceBusReceivedMessage RawMessage(string body, string? sessionId = null, string? messageId = null, IDictionary<string, object>? properties = null) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString(body),
            messageId: messageId ?? Guid.NewGuid().ToString("N"),
            sessionId: sessionId ?? "kind-verifier-00000000-0000-0000-0000-000000000000",
            properties: properties ?? new Dictionary<string, object> { ["tenant_id"] = "dev" });

    private static ConversationCommand ValidCommand(Guid conversationId, Guid commandId) => new(
        commandId, conversationId, Guid.NewGuid(), ConversationCommandKind.StartMission, "Janus",
        ConversationBodies.Create(commandId, ConversationBodyFields.Goal, "goal").Reference, [], null);

    [Fact]
    public async Task InvalidJsonBody_DiscardsWithoutPublishing()
    {
        var publisher = new FakeConversationBus();
        var handler = new ConversationCommandDeadLetterHandler(publisher);
        var message = RawMessage("kind-verifier-8b6b3a8e-3f2b-4a9f-8f7b-2f7c1a2b3c4d");

        var result = await handler.HandleAsync(message, CancellationToken.None);

        Assert.False(result.WasAddressable);
        Assert.Equal(ConversationCommandUnaddressableCategory.InvalidJson, result.DiscardCategory);
        Assert.Empty(publisher.Sent);
    }

    [Fact]
    public async Task MissingTenantId_DiscardsWithoutPublishing()
    {
        var publisher = new FakeConversationBus();
        var handler = new ConversationCommandDeadLetterHandler(publisher);
        var conversationId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        var command = ValidCommand(conversationId, commandId);
        var body = System.Text.Json.JsonSerializer.Serialize(command, ConversationContractsJsonContext.Default.ConversationCommand);
        var message = RawMessage(body, sessionId: conversationId.ToString("N"), messageId: commandId.ToString("N"), properties: new Dictionary<string, object>());

        var result = await handler.HandleAsync(message, CancellationToken.None);

        Assert.False(result.WasAddressable);
        Assert.Equal(ConversationCommandUnaddressableCategory.MissingTenantProperty, result.DiscardCategory);
        Assert.Empty(publisher.Sent);
    }

    [Fact]
    public async Task AddressableMessage_PublishesErrorThenFailed_InOrder()
    {
        var publisher = new FakeConversationBus();
        var handler = new ConversationCommandDeadLetterHandler(publisher);
        var conversationId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        var command = ValidCommand(conversationId, commandId);
        var body = System.Text.Json.JsonSerializer.Serialize(command, ConversationContractsJsonContext.Default.ConversationCommand);
        var message = RawMessage(body, sessionId: conversationId.ToString("N"), messageId: commandId.ToString("N"));

        var result = await handler.HandleAsync(message, CancellationToken.None);

        Assert.True(result.WasAddressable);
        // The Error reason is a body: its one chunk, then the Error fact, then Failed (Phase 54 Task 8).
        Assert.Equal(3, publisher.Sent.Count);
        var chunk = Assert.IsType<SentChunk>(publisher.Sent[0]);
        var error = Assert.IsType<ConversationProgress>(publisher.Sent[1]);
        var failed = Assert.IsType<ConversationProgress>(publisher.Sent[2]);
        Assert.Equal(ConversationEventKind.Error, error.Kind);
        Assert.Equal(ConversationDeterministicIds.DeadLetter(commandId, "command-error"), error.EventId);
        Assert.Equal(error.Reason!.BodyId, chunk.Body.BodyId);
        Assert.Equal((conversationId, "dev"), (chunk.ConversationId, chunk.TenantId));
        Assert.Contains("dead-lettered", publisher.Text(error.Reason), StringComparison.Ordinal);
        Assert.Equal(ConversationEventKind.RunStatus, failed.Kind);
        Assert.Equal(ConversationRunStatus.Failed, failed.RunStatus);
    }
}
