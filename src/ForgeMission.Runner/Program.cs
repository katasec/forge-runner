using ForgeMission.Runner;
using ForgeMission.Runner.Contracts;
using ForgeMission.Runner.Conversations;
using ForgeMission.Runner.Settlement;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

// Source-gen JSON for the transport contract (clean + trim-safe); reflection fallback stays on for
// anything else the host serialises.
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, RunContractsContext.Default));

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

// MissionRef is the normal component boundary: the runner owns OCI pull/cache/load and the
// client supplies only a pinned reference. MissionFile remains for the legacy CLI container path.
var missionRef = builder.Configuration["MissionRef"];
var specs = await RunnerMissionSource.ResolveAsync(builder.Configuration);

var registry = await RunnerRegistry.LoadAsync(
    specs,
    requiredMissionRef: string.IsNullOrWhiteSpace(missionRef) ? null : missionRef);

Console.Error.WriteLine(registry.All.Count == 0
    ? "Runner: no missions loaded (no provider keys set)."
    : $"Runner: loaded {registry.All.Count} mission(s): {string.Join(", ", registry.All.Select(m => m.Label))}.");

builder.Services.AddSingleton(registry);

// Every run segment is settled through the financial queue (Phase 52.1).
SettlementEntryPoint.Add(builder);

// The durable conversation queue consumer, the only entry point that runs missions. Registered
// only when a mission-command listen credential is configured; otherwise no queue consumer runs.
ConversationEntryPoint.AddIfConfigured(builder);

var app = builder.Build();

// Liveness/readiness — ACA probes hit this on the warm runner.
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

// The orchestrator binds only handles whose mission is loadable here (e.g. provider key present).
app.MapGet("/missions", (RunnerRegistry reg) =>
    reg.All.Select(m => new MissionInfo(m.Label, m.Description, m.ArtifactCapabilities)).ToList());

app.Run();
