using ForgeMission.Runner;
using ForgeMission.Runner.Conversations;
using ForgeMission.Runner.Settlement;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

// OpenTelemetry tracing. Captures, per run: the gen_ai.* span from the instrumented IChatClient
// (model + token usage), and the OUTBOUND HTTP span whose `server.address` is the actual provider
// endpoint (api.openai.com vs api.x.ai) — the ground truth for diagnosing a mis-routed @-agent.
// Credential safety: HTTP instrumentation does NOT record request headers (so no Authorization /
// x-api-key), and the chat-client instrumentation leaves EnableSensitiveData off (see
// RunnerExpertRunnerFactory), so prompts/answers/keys never enter a span.
// Console exporter is always on for local visibility; the OTLP exporter self-configures from
// OTEL_EXPORTER_OTLP_ENDPOINT when set (prod), and is a no-op otherwise.
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("forge-runner"))
    .WithTracing(t =>
    {
        t.AddSource(RunnerTelemetry.SourceName)   // gen_ai.* spans
         .AddAspNetCoreInstrumentation()          // inbound HTTP requests
         .AddHttpClientInstrumentation()          // outbound provider call → server.address
         .AddConsoleExporter();
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
            t.AddOtlpExporter();
    });

// Every run segment is settled through the financial queue (Phase 52.1).
SettlementEntryPoint.Add(builder);

// The durable conversation queue consumer, the only entry point that runs missions. Registered
// only when a mission-command listen credential is configured; otherwise no queue consumer runs.
ConversationEntryPoint.AddIfConfigured(builder);

var app = builder.Build();

// Liveness/readiness — ACA probes hit this on the warm runner.
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.Run();
