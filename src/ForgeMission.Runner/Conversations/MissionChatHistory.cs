using System.Text.Json;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using Microsoft.Extensions.AI;

namespace ForgeMission.Runner.Conversations;

/// <summary>Reads a command's <c>MissionInput</c> body — the Host's <see cref="MissionHistory"/> of
/// earlier turns (Phase 58) — into Core's <see cref="ChatHistory"/>. There is one format: a body that
/// is not a non-empty <see cref="MissionHistory"/> fails the turn; nothing falls back to flat text.
/// The Host sends no <c>MissionInput</c> at all when there is no history.</summary>
internal static class MissionChatHistory
{
    public const string InvalidReason = "Chat history body is not a valid MissionHistory (Phase 58 format); retry the turn.";

    public static bool TryRead(string body, out ChatHistory? history)
    {
        history = null;
        var messages = Parse(body)?.Messages;
        if (messages is null || messages.Count == 0 || messages.Any(m => m is null || m.Text is null || !Enum.IsDefined(m.Role)))
            return false;
        history = new ChatHistory(messages.Select(ToChatMessage).ToArray());
        return true;
    }

    private static MissionHistory? Parse(string body)
    {
        try { return MissionHistoryJson.Deserialize(body); }
        catch (JsonException) { return null; }
    }

    private static ChatMessage ToChatMessage(MissionHistoryMessage message) => new(
        message.Role == MissionHistoryRole.Assistant ? ChatRole.Assistant : ChatRole.User, message.Text);
}
