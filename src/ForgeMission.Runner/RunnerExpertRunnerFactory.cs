using ForgeMission.Core.Adapters;
using ForgeMission.Core.Manifest;
using ForgeMission.Core.Runtime;
using Microsoft.Extensions.AI;

namespace ForgeMission.Runner;

/// <summary>
/// The one place this runner builds an LLM-backed <see cref="IExpertRunner"/>, shared by the HTTP
/// <c>/run</c> entry point and the durable queue entry point. Every provider call is
/// OpenTelemetry-instrumented and usage-tracked into the caller's per-run
/// <see cref="UsageAccumulator"/>, so token counts never bleed across concurrent runs.
/// </summary>
internal static class RunnerExpertRunnerFactory
{
    public static IExpertRunner Build(ProviderProfile? profile, UsageAccumulator accumulator)
    {
        if (profile is null)
            return new ExecExpertRunner();

        var instrumented = ForgeMission.ChatClients.ChatClients.BuildChatClient(profile)
            .AsBuilder()
            .UseOpenTelemetry(sourceName: RunnerTelemetry.SourceName)
            .Build();
        return new DirectExpertRunner(new UsageTrackingChatClient(instrumented, accumulator));
    }
}
