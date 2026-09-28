using ForgeMission.Runner.Contracts;

namespace ForgeMission.Runner.Settlement;

/// <summary>
/// The one place a run segment is settled, shared by <c>/run</c>, <c>/run/stream</c>, the
/// <c>/v1</c> doors, and the durable queue entry point. It never throws: the answer is already
/// produced, so a missing member or a failed send is logged and the caller still gets its result
/// (Phase 52.1 ruling). A run with no member is unsettled by design until its caller supplies one.
/// </summary>
public sealed class RunSettlementReporter(IRunSettlementPublisher publisher, ILogger<RunSettlementReporter> logger)
{
    /// <summary>Settle one segment. Sent with <see cref="CancellationToken.None"/> so a client
    /// disconnect after the provider tokens were spent never skips the debit.</summary>
    public async Task SettleAsync(Guid? memberId, string runId, string segment, string missionRef, RunUsage usage)
    {
        if (memberId is not { } member)
        {
            logger.LogWarning(
                "Run {RunId} segment {Segment} ({MissionRef}) is unsettled: no MemberId.", runId, segment, missionRef);
            return;
        }

        try
        {
            await publisher.PublishAsync(new RunSettlement(member, runId, segment, missionRef, usage), CancellationToken.None);
            logger.LogInformation("Settlement sent for {RunId}:{Segment} ({MissionRef}).", runId, segment, missionRef);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Settlement send failed for run {RunId} segment {Segment} (member {MemberId}, {MissionRef}); the run is unbilled.",
                runId, segment, member, missionRef);
        }
    }
}
