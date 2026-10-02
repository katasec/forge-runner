using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace ForgeMission.Runner.Tests;

public sealed class ModelRequestShapeLoggerTests
{
    private static readonly ChatMessage[] Chat =
    [
        new(ChatRole.System, "secret system prompt"),
        new(ChatRole.User, "my name is Ameer"),
        new(ChatRole.Assistant, "Hi Ameer"),
        new(ChatRole.User, "what is my name?"),
    ];

    [Fact]
    public async Task A_call_logs_its_roles_and_counts_and_no_content()
    {
        var logger = new CapturingLogger();
        var client = new ModelRequestShapeLogger(new EchoChatClient(), logger);

        await client.GetResponseAsync(Chat);

        Assert.Equal(["model request (call): system + 3 messages [user, assistant, user]"], logger.Lines);
        AssertNoContent(logger);
    }

    [Fact]
    public async Task A_streamed_call_logs_its_roles_and_counts_and_no_content()
    {
        var logger = new CapturingLogger();
        var client = new ModelRequestShapeLogger(new EchoChatClient(), logger);

        await foreach (var _ in client.GetStreamingResponseAsync(Chat)) { }

        Assert.Equal(["model request (stream): system + 3 messages [user, assistant, user]"], logger.Lines);
        AssertNoContent(logger);
    }

    [Fact]
    public async Task Tool_calls_and_tool_results_are_labelled_without_names_or_arguments()
    {
        var logger = new CapturingLogger();
        var client = new ModelRequestShapeLogger(new EchoChatClient(), logger);
        ChatMessage[] messages =
        [
            new(ChatRole.User, "read notes.txt"),
            new(ChatRole.Assistant, [new FunctionCallContent("call-1", "Read", new Dictionary<string, object?> { ["file_path"] = "notes.txt" })]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "file contents")]),
        ];

        await client.GetResponseAsync(messages);

        var line = Assert.Single(logger.Lines);
        Assert.Equal("model request (call): no system + 3 messages [user, assistant:tool-call, tool]", line);
        Assert.DoesNotContain("Read", line, StringComparison.Ordinal);
        Assert.DoesNotContain("notes", line, StringComparison.Ordinal);
    }

    private static void AssertNoContent(CapturingLogger logger)
    {
        foreach (var text in new[] { "secret", "Ameer", "name" })
            Assert.DoesNotContain(logger.Lines, line => line.Contains(text, StringComparison.Ordinal));
    }

    internal sealed class CapturingLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

    private sealed class EchoChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
