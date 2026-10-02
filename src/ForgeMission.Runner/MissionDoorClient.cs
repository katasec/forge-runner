using System.Diagnostics;
using System.Runtime.CompilerServices;
using ForgeMission.Core.Adapters;
using ForgeMission.Core.Runtime;
using ForgeMission.Runner.Contracts;
using ForgeMission.Runner.Settlement;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace ForgeMission.Runner;

/// <summary>
/// The /v1 wire doors' entry into the mission registry (Phase 42.4 task 2). One instance per
/// door; each call resolves the wire's <c>model</c> field to a mission (<c>"@grok"</c> /
/// <c>"grok"</c> → label <c>Grok</c>, case-insensitive), then runs it on a FRESH usage-tracked
/// provider client + <see cref="MissionChatClient"/> — per-request isolation, mirroring
/// <see cref="MissionRunHandler"/>. A single-mission registry answers regardless of model
/// (wire clients like the claude CLI send provider model ids, not mission labels — the
/// <c>forge claude --container</c> case). Each door call is one run segment, settled to the
/// member ForgeAPI put in <see cref="MemberIdHeader"/> when the call ends (Phase 52.1).
/// </summary>
internal sealed class MissionDoorClient(
    RunnerRegistry registry,
    bool fullConversation,
    IHttpContextAccessor http,
    RunSettlementReporter settlement,
    ILogger modelRequests) : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
    {
        var call = Begin(options);
        try
        {
            return await call.Client.GetResponseAsync(messages, options, ct);
        }
        finally
        {
            await SettleAsync(call);
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var call = Begin(options);
        try
        {
            await foreach (var update in call.Client.GetStreamingResponseAsync(messages, options, ct))
                yield return update;
        }
        finally
        {
            // Also runs when the client disconnects mid-stream: tokens spent so far are settled.
            await SettleAsync(call);
        }
    }

    public void Dispose() { }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    // ------------------------------------------------------------------

    private sealed record DoorCall(
        IChatClient Client, RunnerMission Mission, UsageAccumulator Usage, Stopwatch Clock, Guid? MemberId);

    private DoorCall Begin(ChatOptions? options)
    {
        var mission = ResolveMission(options?.ModelId);
        var usage = new UsageAccumulator();
        var runner = RunnerExpertRunnerFactory.Build(mission.Profile, usage, modelRequests);

        // No cache argument: a tool continuation on this spec-bound wire uses Core's in-process
        // default. A miss (another replica, a restart) re-runs enrichment rather than answering
        // ungrounded.
        var client = new MissionChatClient(
            mission.Ast, mission.Experts, runner, fullConversation,
            webSearch: RunnerWebSearch.Build());
        return new DoorCall(client, mission, usage, Stopwatch.StartNew(), MemberIdHeader.Read(http.HttpContext));
    }

    private Task SettleAsync(DoorCall call) => settlement.SettleAsync(
        call.MemberId,
        Guid.NewGuid().ToString("N"),
        "0",
        call.Mission.Label,
        new RunUsage(call.Usage.InputTokens, call.Usage.OutputTokens, call.Clock.Elapsed.TotalSeconds, call.Mission.Profile?.Model));

    private RunnerMission ResolveMission(string? modelId)
    {
        var handle = (modelId ?? string.Empty).TrimStart('@');
        var match  = registry.All.FirstOrDefault(m =>
            string.Equals(m.Label, handle, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            return match;

        if (registry.All.Count == 1)
            return registry.All.First();

        throw new InvalidOperationException(
            $"Unknown mission '{modelId}'. Loaded: {string.Join(", ", registry.All.Select(m => m.Label))}.");
    }
}
