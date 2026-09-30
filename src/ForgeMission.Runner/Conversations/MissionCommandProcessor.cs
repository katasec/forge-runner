using System.Text.Json;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeMission.Runner.Conversations;

/// <summary>
/// SDK-independent generic command processor. The only recovery state is one command boundary
/// plus a one-fact outbox. A redelivery after the provider boundary is terminally Interrupted;
/// it never recreates a provider request from a transcript. A saved continuation records the
/// engine build and mission package it paused under; a resume against either one changed, or any
/// other unusable continuation, fails the run explicitly — it never resumes on a different version
/// and never ends silently.
///
/// Live-only deltas (Phase 53.8) are the one exception to the outbox: a streamed step's text goes out
/// as batched <c>ParticipantDelta</c> facts, published directly — no outbox, ordinal, or session save —
/// and always before that step's completed fact. A failed delta publish is logged and dropped; the
/// step's final message is the durable record.
/// </summary>
public sealed class MissionCommandProcessor(IReadOnlyDictionary<string, IExpertRunner> runners, string? engineVersion = null,
    ILogger? logger = null, TimeProvider? clock = null)
{
    /// <summary>Convenience: one runner bound to the <c>default</c> profile only.</summary>
    public MissionCommandProcessor(IExpertRunner defaultRunner, string? engineVersion = null)
        : this(new Dictionary<string, IExpertRunner>(StringComparer.Ordinal)
            { [DurableMissionPackageValidator.DefaultProviderProfile] = defaultRunner }, engineVersion) { }

    private readonly GenericDurableMissionExecutor _executor = new(runners);
    private readonly string _engineVersion = engineVersion ?? RunnerBuild.Version;
    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private sealed class WorkerOutboxFailureException(Exception inner) : Exception(inner.Message, inner);

    public async Task<WorkerSessionState> ProcessAsync(
        ConversationCommand command, string tenantId, WorkerSessionState? session,
        Func<WorkerSessionState, CancellationToken, Task> saveSessionAsync,
        Func<ConversationProgress, string, CancellationToken, Task> publishAsync, CancellationToken ct)
    {
        async Task Save(WorkerSessionState state, CancellationToken innerCt)
        {
            try { await saveSessionAsync(state, innerCt); }
            catch (Exception exception) { throw new WorkerOutboxFailureException(exception); }
        }
        async Task Publish(ConversationProgress progress, CancellationToken innerCt)
        {
            try { await publishAsync(progress, tenantId, innerCt); }
            catch (Exception exception) { throw new WorkerOutboxFailureException(exception); }
        }
        async Task<WorkerSessionState> Send(WorkerSessionState current, ConversationProgress progress, CancellationToken innerCt)
        {
            var pending = current with { PendingProgressJson = JsonSerializer.Serialize(progress, ConversationContractsJsonContext.Default.ConversationProgress) };
            await Save(pending, innerCt);
            await Publish(progress, innerCt);
            var sent = pending with { PendingProgressJson = null, NextProgressOrdinal = pending.NextProgressOrdinal + 1 };
            await Save(sent, innerCt);
            return sent;
        }

        if (session?.PendingProgressJson is { } pendingJson)
        {
            var pending = JsonSerializer.Deserialize(pendingJson, ConversationContractsJsonContext.Default.ConversationProgress)
                ?? throw new InvalidOperationException("Pending progress deserialized to null.");
            await Publish(pending, ct);
            session = session with { PendingProgressJson = null, NextProgressOrdinal = session.NextProgressOrdinal + 1 };
            await Save(session, ct);
        }
        if (session is { } replay && replay.CurrentCommandId == command.CommandId)
        {
            if (replay.Phase != WorkerSessionPhase.ExecutingProvider) return replay;
            var terminal = await Send(replay, Progress(command, replay.NextProgressOrdinal, ConversationEventKind.RunStatus,
                ConversationParticipant.Forge, runStatus: ConversationRunStatus.Interrupted), ct);
            terminal = terminal with { Phase = WorkerSessionPhase.Terminal };
            await Save(terminal, ct);
            return terminal;
        }
        if (command.Kind == ConversationCommandKind.ContinueAfterTool)
            return await ContinueAsync(command, session, Save, Send,
                new DeltaPublisher(command, tenantId, publishAsync, new ConversationDeltaBatcher(_clock), _logger), ct);
        if (command.Kind != ConversationCommandKind.StartMission || session is { Phase: not WorkerSessionPhase.Terminal })
            return session ?? new WorkerSessionState(command.CommandId, command.RunId, WorkerSessionPhase.Terminal, 0, null);

        string? packageReason = null;
        if (command.RunId is null || command.Launch?.Package is null ||
            !GenericDurableMissionExecutor.TryPackage(command.Launch.Package, out _, out packageReason))
        {
            var rejected = new WorkerSessionState(command.CommandId, command.RunId, WorkerSessionPhase.ExecutingProvider, 0, null);
            await Save(rejected, ct);
            return await CompleteAsync(command, rejected,
                new MissionResult(command.MissionRef, string.Empty, MissionStatus.Fail, packageReason ?? "Unsupported legacy mission command."), Send, Save, ct);
        }

        var state = new WorkerSessionState(command.CommandId, command.RunId, WorkerSessionPhase.ExecutingProvider, 0, null,
            command.Launch.Package.PackageHash);
        await Save(state, ct);
        var deltas = new DeltaPublisher(command, tenantId, publishAsync, new ConversationDeltaBatcher(_clock), _logger);
        async Task Trace(PipelineTraceEvent trace, CancellationToken innerCt)
        {
            if (await deltas.HandleAsync(trace, innerCt)) return;
            ConversationProgress? fact = trace switch
            {
                PipelineStepStarted started => Progress(command, state.NextProgressOrdinal, ConversationEventKind.ParticipantStarted,
                    ConversationParticipant.Forge, started.Attempt, text: $"{started.MissionName}:{started.ExpertName}"),
                PipelineStepCompleted completed => Progress(command, state.NextProgressOrdinal,
                    string.Equals(completed.Envelope.Status, "pass", StringComparison.OrdinalIgnoreCase)
                        ? ConversationEventKind.ParticipantMessage : ConversationEventKind.Error,
                    ConversationParticipant.Forge, completed.Attempt,
                    text: string.Equals(completed.Envelope.Status, "pass", StringComparison.OrdinalIgnoreCase) ? completed.Envelope.Text : null,
                    reason: string.Equals(completed.Envelope.Status, "pass", StringComparison.OrdinalIgnoreCase) ? null : completed.Envelope.Reason ?? completed.Envelope.Text),
                _ => null,
            };
            if (fact is not null) state = await Send(state, fact, innerCt);
        }

        MissionResult result;
        try { result = await _executor.RunAsync(command.Launch.Package, command.MissionInput ?? command.Goal, command.Launch.Profile, Trace, ct); }
        catch (Exception exception) when (!ct.IsCancellationRequested && exception is not WorkerOutboxFailureException)
        { result = new MissionResult(command.MissionRef, string.Empty, MissionStatus.Fail, exception.Message); }
        if (result.Pause is { } pause)
            return await PauseAsync(command, state, pause, Send, Save, ct);
        return await CompleteAsync(command, state, result, Send, Save, ct);
    }

    private async Task<WorkerSessionState> ContinueAsync(ConversationCommand command, WorkerSessionState? session,
        Func<WorkerSessionState, CancellationToken, Task> save,
        Func<WorkerSessionState, ConversationProgress, CancellationToken, Task<WorkerSessionState>> send,
        DeltaPublisher deltas, CancellationToken ct)
    {
        var rejection = ContinuationRejection(command, session);
        if (rejection is not null)
        {
            var failing = (session ?? new WorkerSessionState(command.CommandId, command.RunId, WorkerSessionPhase.ExecutingProvider, 0, null))
                with { CurrentCommandId = command.CommandId, RunId = command.RunId, Phase = WorkerSessionPhase.ExecutingProvider, OpaqueContinuation = null };
            await save(failing, ct);
            return await CompleteAsync(command, failing,
                new MissionResult(command.MissionRef, string.Empty, MissionStatus.Fail, rejection), send, save, ct);
        }
        var state = session! with { CurrentCommandId = command.CommandId, Phase = WorkerSessionPhase.ExecutingProvider, OpaqueContinuation = null };
        await save(state, ct);
        async Task Trace(PipelineTraceEvent trace, CancellationToken innerCt)
        {
            if (await deltas.HandleAsync(trace, innerCt)) return;
            ConversationProgress? fact = trace switch
            {
                PipelineStepStarted started => Progress(command, state.NextProgressOrdinal, ConversationEventKind.ParticipantStarted,
                    ConversationParticipant.Forge, started.Attempt, text: $"{started.MissionName}:{started.ExpertName}"),
                PipelineStepCompleted completed => Progress(command, state.NextProgressOrdinal,
                    string.Equals(completed.Envelope.Status, "pass", StringComparison.OrdinalIgnoreCase) ? ConversationEventKind.ParticipantMessage : ConversationEventKind.Error,
                    ConversationParticipant.Forge, completed.Attempt,
                    text: string.Equals(completed.Envelope.Status, "pass", StringComparison.OrdinalIgnoreCase) ? completed.Envelope.Text : null,
                    reason: string.Equals(completed.Envelope.Status, "pass", StringComparison.OrdinalIgnoreCase) ? null : completed.Envelope.Reason ?? completed.Envelope.Text),
                _ => null,
            };
            if (fact is not null) state = await send(state, fact, innerCt);
        }
        MissionResult result;
        try { result = await _executor.ResumeAsync(command.Launch!.Package!, command.Launch.Profile, command.OpaqueContinuation!,
            command.ProviderToolCallId!, command.ToolResult!, Trace, ct); }
        catch (Exception exception) when (!ct.IsCancellationRequested && exception is not WorkerOutboxFailureException)
        { result = new MissionResult(command.MissionRef, string.Empty, MissionStatus.Fail, exception.Message); }
        if (result.Failure is { } failure and (PipelineFailure.InvalidContinuation or PipelineFailure.DuplicateContinuation
                or PipelineFailure.LateContinuation))
            result = result with { FailReason = $"Continuation rejected ({failure}); retry the turn." };
        if (result.Pause is { } pause) return await PauseAsync(command, state, pause, send, save, ct);
        return await CompleteAsync(command, state, result, send, save, ct);
    }

    // Every reason a ContinueAfterTool command cannot resume, or null when it can. Each one fails
    // the run with an explicit reason; the runner never resumes on a changed engine or package.
    private string? ContinuationRejection(ConversationCommand command, WorkerSessionState? session)
    {
        if (session is null)
            return "Continuation rejected: no paused run is recorded for this conversation; retry the turn.";
        if (session.Phase != WorkerSessionPhase.WaitingForHands)
            return $"Continuation rejected: the run is not waiting for a tool result (phase {session.Phase}); retry the turn.";
        if (session.RunId != command.RunId)
            return "Continuation rejected: the tool result belongs to a different run; retry the turn.";
        if (command.Launch?.Package is null || command.ToolResult is null ||
            string.IsNullOrWhiteSpace(command.OpaqueContinuation) || string.IsNullOrWhiteSpace(command.ProviderToolCallId))
            return "Continuation rejected: the resume command is missing its package, tool result, continuation, or tool call id; retry the turn.";
        if (!string.Equals(session.PackageHash, command.Launch.Package.PackageHash, StringComparison.Ordinal))
            return $"Continuation version mismatch: paused under mission package {session.PackageHash ?? "(none)"}, " +
                   $"resumed with {command.Launch.Package.PackageHash}; retry the turn.";
        if (!string.Equals(session.EngineVersion, _engineVersion, StringComparison.Ordinal))
            return $"Continuation version mismatch: paused under engine {session.EngineVersion ?? "(none)"}, " +
                   $"resumed on {_engineVersion}; retry the turn.";
        return null;
    }

    private async Task<WorkerSessionState> PauseAsync(ConversationCommand command, WorkerSessionState state,
        PipelineToolPause pause, Func<WorkerSessionState, ConversationProgress, CancellationToken, Task<WorkerSessionState>> send,
        Func<WorkerSessionState, CancellationToken, Task> save, CancellationToken ct)
    {
        var requestId = ConversationDeterministicIds.MissionHandsRequest(command.ConversationId, command.CommandId, state.NextProgressOrdinal);
        var request = new MissionToolRequest(requestId, command.ConversationId, command.CommandId,
            string.Join('/', pause.MissionPath), pause.ExpertName, pause.ToolCall.CallId, pause.ToolCall.Name,
            pause.ToolCall.Arguments);
        state = state with { Phase = WorkerSessionPhase.WaitingForHands, OpaqueContinuation = pause.Continuation.Payload,
            EngineVersion = _engineVersion };
        await save(state, ct);
        var progress = Progress(command, state.NextProgressOrdinal, ConversationEventKind.MissionHandsRequested,
            ConversationParticipant.Forge, attempt: pause.Attempt, missionHandsRequest: request)
            // The continuation rides the internal progress fact only; the Host keeps it and never
            // puts it on the client-facing request (Phase 52.1).
            with { EventId = requestId, OpaqueContinuation = pause.Continuation.Payload };
        return await send(state, progress, ct);
    }

    private static async Task<WorkerSessionState> CompleteAsync(ConversationCommand command, WorkerSessionState state,
        MissionResult result, Func<WorkerSessionState, ConversationProgress, CancellationToken, Task<WorkerSessionState>> send,
        Func<WorkerSessionState, CancellationToken, Task> save, CancellationToken ct)
    {
        if (result.Status == MissionStatus.Fail)
            state = await send(state, Progress(command, state.NextProgressOrdinal, ConversationEventKind.Error,
                ConversationParticipant.Forge, reason: result.FailReason ?? "Generic mission failed."), ct);
        else if (!string.IsNullOrWhiteSpace(result.Text))
            state = await send(state, Progress(command, state.NextProgressOrdinal, ConversationEventKind.ParticipantMessage,
                ConversationParticipant.Forge, text: result.Text), ct);
        state = await send(state, Progress(command, state.NextProgressOrdinal, ConversationEventKind.RunStatus,
            ConversationParticipant.Forge, runStatus: result.Status == MissionStatus.Pass ? ConversationRunStatus.Completed : ConversationRunStatus.Failed), ct);
        state = state with { Phase = WorkerSessionPhase.Terminal };
        await save(state, ct);
        return state;
    }

    /// <summary>Turns a command's <see cref="PipelineStepDelta"/> facts into batched live-only
    /// deltas. Any other trace fact first sends what is buffered, so a step's text always precedes
    /// its completed fact.</summary>
    private sealed class DeltaPublisher(ConversationCommand command, string tenantId,
        Func<ConversationProgress, string, CancellationToken, Task> publishAsync, ConversationDeltaBatcher batcher, ILogger logger)
    {
        /// <summary>True when the fact was a delta and needs nothing more.</summary>
        public async Task<bool> HandleAsync(PipelineTraceEvent trace, CancellationToken ct)
        {
            if (trace is PipelineStepDelta delta)
            {
                if (batcher.Add(delta.Text) is { } ready)
                    await PublishAsync(ready, delta.Attempt, ct);
                return true;
            }

            if (batcher.Drain() is { } rest)
                await PublishAsync(rest, trace.Attempt, ct);
            return false;
        }

        private async Task PublishAsync(string text, int attempt, CancellationToken ct)
        {
            var progress = new ConversationProgress(Guid.NewGuid(), command.ConversationId, command.RunId,
                ConversationEventKind.ParticipantDelta, ConversationParticipant.Forge, attempt, text,
                null, null, null, null, null, null, DateTimeOffset.UtcNow);
            try
            {
                await publishAsync(progress, tenantId, ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Dropped live delta '{EventId}' for command '{CommandId}': publish failed.",
                    progress.EventId, command.CommandId);
            }
        }
    }

    private static ConversationProgress Progress(ConversationCommand command, int ordinal, ConversationEventKind kind,
        ConversationParticipant participant, int? attempt = null, string? text = null, string? reason = null,
        ConversationRunStatus? runStatus = null, MissionToolRequest? missionHandsRequest = null) => new(
            ConversationDeterministicIds.Progress(command.CommandId, ordinal), command.ConversationId, command.RunId,
            kind, participant, attempt, text, reason, null, null, null, null, runStatus, DateTimeOffset.UtcNow, missionHandsRequest);
}
