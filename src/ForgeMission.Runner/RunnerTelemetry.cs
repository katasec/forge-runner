namespace ForgeMission.Runner;

/// <summary>
/// The runner's tracing surface. This source name carries the <c>gen_ai.*</c> spans that
/// <c>UseOpenTelemetry</c> emits from the wrapped <see cref="Microsoft.Extensions.AI.IChatClient"/>
/// (we pass this name as its <c>sourceName</c>). Those spans carry the model and token usage —
/// never the API key. Combined with the HTTP client instrumentation's <c>server.address</c>, a trace
/// shows exactly which endpoint + model each <c>@</c>-agent hit, which is the ground truth that a
/// "wrong provider" bug (e.g. @openai answering as xAI) would otherwise hide.
/// </summary>
internal static class RunnerTelemetry
{
    public const string SourceName = "ForgeMission.Runner";
}
