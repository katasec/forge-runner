namespace ForgeMission.Runner.Conversations;

/// <summary>
/// Groups a streamed step's text chunks into live-only deltas (Phase 53.8): the first chunk goes out
/// at once, then the buffer goes out when <see cref="Interval"/> has passed since the last send or it
/// holds <see cref="MaxChars"/> characters. The check runs as each chunk arrives; there is no timer.
/// <see cref="Drain"/> returns the remainder, which the processor sends before the step's completed
/// message. Pure: it sends nothing itself.
/// </summary>
internal sealed class ConversationDeltaBatcher(TimeProvider clock)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);
    public const int MaxChars = 16 * 1024;

    private readonly System.Text.StringBuilder _buffer = new();
    private long? _lastSent;

    /// <summary>Adds a chunk; returns the text to send now, or null to keep buffering.</summary>
    public string? Add(string chunk)
    {
        _buffer.Append(chunk);
        var due = _lastSent is not { } last
            || clock.GetElapsedTime(last) >= Interval
            || _buffer.Length >= MaxChars;
        return due ? Take() : null;
    }

    /// <summary>The buffered remainder, or null when nothing is waiting. Starts the next step fresh.</summary>
    public string? Drain()
    {
        var rest = _buffer.Length == 0 ? null : _buffer.ToString();
        _buffer.Clear();
        _lastSent = null;
        return rest;
    }

    private string Take()
    {
        var text = _buffer.ToString();
        _buffer.Clear();
        _lastSent = clock.GetTimestamp();
        return text;
    }
}
