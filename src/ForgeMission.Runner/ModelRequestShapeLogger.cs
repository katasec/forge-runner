using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace ForgeMission.Runner;

/// <summary>
/// Logs the shape of every model request this runner sends (Phase 58, D6 layer 1): whether it is a
/// plain or streamed call, the system-message count, and the role of each other message, in order —
/// e.g. <c>model request (stream): system + 3 messages [user, assistant, user]</c>. Always on, with no
/// setting. It never logs message text, tool names, or the model id.
/// </summary>
internal sealed class ModelRequestShapeLogger(IChatClient inner, ILogger logger) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        Log("call", list);
        return base.GetResponseAsync(list, options, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        Log("stream", list);
        return base.GetStreamingResponseAsync(list, options, cancellationToken);
    }

    private void Log(string mode, IReadOnlyList<ChatMessage> messages) =>
        logger.LogInformation("model request ({Mode}): {Shape}", mode, Shape(messages));

    /// <summary>The request's roles and counts only, never its content.</summary>
    internal static string Shape(IReadOnlyList<ChatMessage> messages)
    {
        var systemCount = messages.Count(m => m.Role == ChatRole.System);
        var roles = messages.Where(m => m.Role != ChatRole.System).Select(RoleLabel).ToList();
        var system = systemCount switch { 0 => "no system", 1 => "system", _ => $"{systemCount} system" };
        return $"{system} + {roles.Count} messages [{string.Join(", ", roles)}]";
    }

    private static string RoleLabel(ChatMessage message) =>
        message.Role == ChatRole.Assistant && message.Contents.OfType<FunctionCallContent>().Any()
            ? "assistant:tool-call"
            : message.Role.Value;
}
