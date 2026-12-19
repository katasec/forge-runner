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
/// Bodies (Phase 54 Task 8): a command carries body references, read through
/// <c>readBodyAsync</c> before the provider boundary is saved, so a read failure leaves the session
/// untouched and the caller abandons the command for retry. A fact's bodies are sent as chunks
/// before its outbox save; the outbox keeps only the small fact. So a saved pending fact always has
/// its chunks on the broker, and a crash before that save is an ordinary Interrupted redelivery.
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
        IConversationProgressPublisher publisher,
        Func<ConversationBodyReference, CancellationToken, Task<string>> readBodyAsync, CancellationToken ct) =>
        await ProcessAsync(command, tenantId, session, saveSessionAsync, publisher, readBodyAsync, ct, null);

    public async Task<WorkerSessionState> ProcessAsync(
        ConversationCommand command, string tenantId, WorkerSessionState? session,
        Func<WorkerSessionState, CancellationToken, Task> saveSessionAsync,
        IConversationProgressPublisher publisher,
        Func<ConversationBodyReference, CancellationToken, Task<string>> readBodyAsync, CancellationToken ct,
        Func<MissionContentReference, CancellationToken, Task<byte[]>>? readContentAsync)
    {
        GenericDurableMissionExecutor.TryPackage(command.Launch?.Package, out var package, out var reason);
        return await ProcessAsync(command, tenantId, session, package, reason, saveSessionAsync, publisher, readBodyAsync, ct, readContentAsync);
    }

    internal async Task<WorkerSessionState> ProcessAsync(
        ConversationCommand command, string tenantId, WorkerSessionState? session,
        ValidatedDurableMissionPackage? package, string? packageReason,
        Func<WorkerSessionState, CancellationToken, Task> saveSessionAsync,
        IConversationProgressPublisher publisher,
        Func<ConversationBodyReference, CancellationToken, Task<string>> readBodyAsync, CancellationToken ct,
        Func<MissionContentReference, CancellationToken, Task<byte[]>>? readContentAsync)
    {
        var outbox = new Outbox(command, tenantId, saveSessionAsync, publisher);
        if (session?.PendingProgressJson is not null)
            session = await outbox.FlushPendingAsync(session, ct);
        if (session is { } replay && replay.CurrentCommandId == command.CommandId)
            return await ReplayAsync(command, replay, outbox, ct);

        var deltas = new DeltaPublisher(command, tenantId, publisher, new ConversationDeltaBatcher(_clock), _logger);
        if (command.Kind == ConversationCommandKind.ContinueAfterTool)
            return await ContinueAsync(command, session, package, packageReason, outbox, deltas, readBodyAsync, ct, readContentAsync);
        if (command.Kind != ConversationCommandKind.StartMission || session is { Phase: not WorkerSessionPhase.Terminal })
            return session ?? new WorkerSessionState(command.CommandId, command.RunId, WorkerSessionPhase.Terminal, 0, null);
        return await StartAsync(command, package, packageReason, outbox, deltas, readBodyAsync, ct, readContentAsync);
    }

    /// <summary>A redelivery of the command this session already holds: a no-op unless it crossed the
    /// provider boundary, which is terminally Interrupted.</summary>
    private static async Task<WorkerSessionState> ReplayAsync(ConversationCommand command, WorkerSessionState replay, Outbox outbox, CancellationToken ct)
    {
        if (replay.Phase != WorkerSessionPhase.ExecutingProvider) return replay;
        var terminal = await outbox.SendAsync(replay, ConversationFacts.RunStatus(command,
            FactId(command, replay.NextProgressOrdinal), ConversationRunStatus.Interrupted), ct);
        terminal = terminal with { Phase = WorkerSessionPhase.Terminal };
        await outbox.SaveAsync(terminal, ct);
        return terminal;
    }

    private async Task<WorkerSessionState> StartAsync(ConversationCommand command, ValidatedDurableMissionPackage? package,
        string? packageReason, Outbox outbox, DeltaPublisher deltas,
        Func<ConversationBodyReference, CancellationToken, Task<string>> readBodyAsync, CancellationToken ct,
        Func<MissionContentReference, CancellationToken, Task<byte[]>>? readContentAsync)
    {
        if (command.RunId is null || command.Launch?.Package is null)
            return await RejectStartAsync(command, "Unsupported legacy mission command.", outbox, ct);
        if (package is null)
            return await RejectStartAsync(command, packageReason ?? "Unsupported legacy mission command.", outbox, ct);

        // Read before the provider boundary is saved: a failed read leaves the session untouched.
        // Goal is always the root input; MissionInput, when present, holds only the earlier turns.
        using var workspace = await MaterializeInputsAsync(command, package, readBodyAsync, readContentAsync, ct);
        if (await ReadHistoryAsync(command, readBodyAsync, ct) is not { } history)
            return await RejectStartAsync(command, MissionChatHistory.InvalidReason, outbox, ct);
        var state = new WorkerSessionState(command.CommandId, command.RunId, WorkerSessionPhase.ExecutingProvider, 0, null,
            command.Launch.Package.PackageHash);
        await outbox.SaveAsync(state, ct);
        using var progressGate = new SemaphoreSlim(1, 1);
        async Task Trace(PipelineTraceEvent trace, CancellationToken innerCt)
        {
            await progressGate.WaitAsync(innerCt);
            try { state = await PublishTraceAsync(command, state, trace, workspace, outbox, deltas, innerCt); }
            finally { progressGate.Release(); }
        }

        MissionResult result;
        try { result = await _executor.RunAsync(package, workspace.ContextVars, workspace.ExecutionWorkspace, history, command.Launch.Profile, Trace, ct); }
        catch (Exception exception) when (!ct.IsCancellationRequested && exception is not WorkerOutboxFailureException)
        { result = new MissionResult(command.MissionRef, string.Empty, MissionStatus.Fail, exception.Message); }
        return await FinishExecutionAsync(command, state, result, outbox, progressGate, ct);
    }

    private async Task<WorkerSessionState> ContinueAsync(ConversationCommand command, WorkerSessionState? session,
        ValidatedDurableMissionPackage? package, string? packageReason,
        Outbox outbox, DeltaPublisher deltas, Func<ConversationBodyReference, CancellationToken, Task<string>> readBodyAsync,
        CancellationToken ct, Func<MissionContentReference, CancellationToken, Task<byte[]>>? readContentAsync)
    {
        if (ContinuationRejection(command, session) is { } rejection)
            return await RejectContinuationAsync(command, session, rejection, outbox, ct);
        if (package is null)
            return await RejectContinuationAsync(command, session, packageReason!, outbox, ct);

        // Read before the provider boundary is saved: a failed read leaves the session untouched.
        // The continuation carries the start command's MissionInput, so the resumed run has the same history.
        using var workspace = await MaterializeInputsAsync(command, package, readBodyAsync, readContentAsync, ct);
        var continuation = await readBodyAsync(command.OpaqueContinuation!, ct);
        var toolContent = command.ToolResult!.Content is { } content ? await readBodyAsync(content, ct) : null;
        if (await ReadHistoryAsync(command, readBodyAsync, ct) is not { } history)
            return await RejectContinuationAsync(command, session, MissionChatHistory.InvalidReason, outbox, ct);
        var state = session! with { CurrentCommandId = command.CommandId, Phase = WorkerSessionPhase.ExecutingProvider };
        await outbox.SaveAsync(state, ct);
        using var progressGate = new SemaphoreSlim(1, 1);
        async Task Trace(PipelineTraceEvent trace, CancellationToken innerCt)
        {
            await progressGate.WaitAsync(innerCt);
            try { state = await PublishTraceAsync(command, state, trace, workspace, outbox, deltas, innerCt); }
            finally { progressGate.Release(); }
        }
        MissionResult result;
        try { result = await _executor.ResumeAsync(package, command.Launch!.Profile, history, workspace.ExecutionWorkspace, continuation,
            command.ProviderToolCallId!, toolContent, command.ToolResult.IsError, Trace, ct); }
        catch (Exception exception) when (!ct.IsCancellationRequested && exception is not WorkerOutboxFailureException)
        { result = new MissionResult(command.MissionRef, string.Empty, MissionStatus.Fail, exception.Message); }
        if (result.Failure is { } failure and (PipelineFailure.InvalidContinuation or PipelineFailure.DuplicateContinuation
                or PipelineFailure.LateContinuation))
            result = result with { FailReason = $"Continuation rejected ({failure}); retry the turn." };
        return await FinishExecutionAsync(command, state, result, outbox, progressGate, ct);
    }

    private async Task<WorkerSessionState> FinishExecutionAsync(ConversationCommand command, WorkerSessionState state,
        MissionResult result, Outbox outbox, SemaphoreSlim progressGate, CancellationToken ct)
    {
        await progressGate.WaitAsync(ct);
        try
        {
            return result.Pause is { } pause ? await PauseAsync(command, state, pause, outbox, ct)
                : await CompleteAsync(command, state, result, outbox, ct);
        }
        finally { progressGate.Release(); }
    }

    private static async Task<WorkerSessionState> PublishTraceAsync(ConversationCommand command, WorkerSessionState state,
        PipelineTraceEvent trace, RunWorkspace workspace, Outbox outbox, DeltaPublisher deltas, CancellationToken ct)
    {
        outbox.ThrowIfFailed();
        if (await deltas.HandleAsync(trace, ct)) return state;
        if (trace is PipelineStepCompleted { ExpertKind: "exec" } completed &&
            string.Equals(completed.Envelope.Status, "pass", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var (artifact, bytes) in await workspace.CollectStepOutputsAsync(command.RunId!.Value, trace.StepKey, trace.Attempt, ct))
            {
                state = await outbox.SendAsync(state, ConversationFacts.Artifact(command,
                    FactId(command, state.NextProgressOrdinal), trace.Attempt, artifact, bytes), ct);
                workspace.RegisterOutput(artifact);
            }
        }
        return StepFact(command, state.NextProgressOrdinal, trace) is { } fact
            ? await outbox.SendAsync(state, fact, ct) : state;
    }

    private static async Task<RunWorkspace> MaterializeInputsAsync(ConversationCommand command, ValidatedDurableMissionPackage package,
        Func<ConversationBodyReference, CancellationToken, Task<string>> readBodyAsync,
        Func<MissionContentReference, CancellationToken, Task<byte[]>>? readContentAsync, CancellationToken ct)
    {
        MissionNamedInputs? inputs;
        try
        {
            inputs = command.NamedInputs is null
                ? new MissionNamedInputs(new() { [package.Input.RootInputName] = await readBodyAsync(command.Goal, ct) }, [])
                : JsonSerializer.Deserialize(await readBodyAsync(command.NamedInputs, ct),
                    ConversationContractsJsonContext.StrictMissionInputs.MissionNamedInputs);
        }
        catch (JsonException exception)
        { throw new ConversationBodyReadException(ConversationBodyReadFailure.HashMismatch, "Canonical named inputs are invalid.", exception); }
        if (inputs?.Strings is null || inputs.Artifacts is null ||
            inputs.Strings.Count + inputs.Artifacts.Count > MissionContentLimits.MaxInputCount ||
            inputs.Artifacts.Values.Any(item => item is null || item.Kind != MissionContentKind.Input ||
                item.ByteLength < 0 || item.ByteLength > MissionContentLimits.MaxContentBytes) ||
            inputs.Artifacts.Values.Sum(item => item.ByteLength) > MissionContentLimits.MaxInputBytes)
            throw new ConversationBodyReadException(ConversationBodyReadFailure.HashMismatch, "Canonical named inputs are invalid.");
        if (!DurableMissionPackageValidator.TryValidateInputNames(package,
                inputs.Strings.Keys.Concat(inputs.Artifacts.Keys).ToArray(), out var reason))
            throw new ConversationBodyReadException(ConversationBodyReadFailure.HashMismatch, reason!);
        return await RunWorkspace.CreateAsync(inputs, package, readContentAsync ?? ((_, _) =>
            throw new ConversationBodyReadException(ConversationBodyReadFailure.Transport, "Content reader is unavailable.")), ct);
    }

    /// <summary>The command's earlier turns: an empty history when it carries none (a first turn), the
    /// parsed history when its body is a valid <see cref="MissionHistory"/>, or null when it is not. A
    /// durable chat run always carries a history, empty or not: that is what makes Core seed step 1's
    /// input with the Goal instead of "Begin.".</summary>
    private static async Task<ChatHistory?> ReadHistoryAsync(ConversationCommand command,
        Func<ConversationBodyReference, CancellationToken, Task<string>> readBodyAsync, CancellationToken ct)
    {
        if (command.MissionInput is null) return new ChatHistory([]);
        return MissionChatHistory.TryRead(await readBodyAsync(command.MissionInput, ct), out var history) ? history : null;
    }

    /// <summary>Fails a start that cannot run, before any provider call: the run ends with
    /// <paramref name="reason"/> as its error.</summary>
    private static async Task<WorkerSessionState> RejectStartAsync(ConversationCommand command, string reason,
        Outbox outbox, CancellationToken ct)
    {
        var rejected = new WorkerSessionState(command.CommandId, command.RunId, WorkerSessionPhase.ExecutingProvider, 0, null);
        await outbox.SaveAsync(rejected, ct);
        return await CompleteAsync(command, rejected,
            new MissionResult(command.MissionRef, string.Empty, MissionStatus.Fail, reason), outbox, ct);
    }

    /// <summary>Fails a continuation that cannot resume, before any provider call: the run ends with
    /// <paramref name="reason"/> as its error.</summary>
    private static async Task<WorkerSessionState> RejectContinuationAsync(ConversationCommand command,
        WorkerSessionState? session, string reason, Outbox outbox, CancellationToken ct)
    {
        var failing = (session ?? new WorkerSessionState(command.CommandId, command.RunId, WorkerSessionPhase.ExecutingProvider, 0, null))
            with { CurrentCommandId = command.CommandId, RunId = command.RunId, Phase = WorkerSessionPhase.ExecutingProvider };
        await outbox.SaveAsync(failing, ct);
        return await CompleteAsync(command, failing,
            new MissionResult(command.MissionRef, string.Empty, MissionStatus.Fail, reason), outbox, ct);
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
            command.OpaqueContinuation is null || string.IsNullOrWhiteSpace(command.ProviderToolCallId))
            return "Continuation rejected: the resume command is missing its package, tool result, continuation, or tool call id; retry the turn.";
        if (!string.Equals(session.PackageHash, command.Launch.Package.PackageHash, StringComparison.Ordinal))
            return $"Continuation version mismatch: paused under mission package {session.PackageHash ?? "(none)"}, " +
                   $"resumed with {command.Launch.Package.PackageHash}; retry the turn.";
        if (!string.Equals(session.EngineVersion, _engineVersion, StringComparison.Ordinal))
            return $"Continuation version mismatch: paused under engine {session.EngineVersion ?? "(none)"}, " +
                   $"resumed on {_engineVersion}; retry the turn.";
        return null;
    }

    /// <summary>The hands request goes out with the WaitingForHands phase in the same outbox save,
    /// after its argument and continuation chunks: a crash before that save is Interrupted, a crash
    /// after it republishes the request. The continuation is never kept in session state.</summary>
    private async Task<WorkerSessionState> PauseAsync(ConversationCommand command, WorkerSessionState state,
        PipelineToolPause pause, Outbox outbox, CancellationToken ct)
    {
        var requestId = ConversationDeterministicIds.MissionHandsRequest(command.ConversationId, command.CommandId, state.NextProgressOrdinal);
        OutgoingFact request;
        try
        {
            request = ConversationFacts.HandsRequest(command, requestId, pause.Attempt, string.Join('/', pause.MissionPath),
                pause.ExpertName, pause.ToolCall.CallId, pause.ToolCall.Name, pause.ToolCall.Arguments.GetRawText(),
                pause.Continuation.Payload);
        }
        catch (ConversationBodyTooLargeException tooLarge)
        {
            return await CompleteAsync(command, state,
                new MissionResult(command.MissionRef, string.Empty, MissionStatus.Fail, tooLarge.Message), outbox, ct);
        }
        return await outbox.SendAsync(state with { Phase = WorkerSessionPhase.WaitingForHands, EngineVersion = _engineVersion }, request, ct);
    }

    /// <summary>Sends the run's final message or error, then its status. A final text over the body
    /// cap fails the run with a short fixed reason.</summary>
    private static async Task<WorkerSessionState> CompleteAsync(ConversationCommand command, WorkerSessionState state,
        MissionResult result, Outbox outbox, CancellationToken ct)
    {
        var completed = result.Status == MissionStatus.Pass;
        OutgoingFact? final = null;
        if (result.Status == MissionStatus.Fail)
            final = ConversationFacts.Error(command, FactId(command, state.NextProgressOrdinal), null, result.FailReason ?? "Generic mission failed.");
        else if (!string.IsNullOrWhiteSpace(result.Text))
            (final, completed) = FinalMessage(command, state.NextProgressOrdinal, result.Text, completed);

        if (final is not null)
            state = await outbox.SendAsync(state, final, ct);
        state = await outbox.SendAsync(state, ConversationFacts.RunStatus(command, FactId(command, state.NextProgressOrdinal),
            completed ? ConversationRunStatus.Completed : ConversationRunStatus.Failed), ct);
        state = state with { Phase = WorkerSessionPhase.Terminal };
        await outbox.SaveAsync(state, ct);
        return state;
    }

    private static (OutgoingFact Fact, bool Completed) FinalMessage(ConversationCommand command, int ordinal, string text, bool completed)
    {
        try
        {
            return (ConversationFacts.Message(command, FactId(command, ordinal), null, text), completed);
        }
        catch (ConversationBodyTooLargeException tooLarge)
        {
            return (ConversationFacts.Error(command, FactId(command, ordinal), null, tooLarge.Message), false);
        }
    }

    /// <summary>The durable fact for a step trace, or null for traces that produce none. An
    /// over-cap step output throws out of the trace, and the run fails with its short reason.</summary>
    private static OutgoingFact? StepFact(ConversationCommand command, int ordinal, PipelineTraceEvent trace)
    {
        var eventId = FactId(command, ordinal);
        return trace switch
        {
            PipelineStepStarted started => ConversationFacts.Started(command, eventId, started.Attempt, $"{started.MissionName}:{started.ExpertName}"),
            PipelineStepCompleted completed when string.Equals(completed.Envelope.Status, "pass", StringComparison.OrdinalIgnoreCase)
                => ConversationFacts.Message(command, eventId, completed.Attempt, completed.Envelope.Text),
            PipelineStepCompleted completed => ConversationFacts.Error(command, eventId, completed.Attempt,
                completed.Envelope.Reason ?? completed.Envelope.Text),
            _ => null,
        };
    }

    private static Guid FactId(ConversationCommand command, int ordinal) => ConversationDeterministicIds.Progress(command.CommandId, ordinal);

    /// <summary>The one-fact outbox over the session. Send order: the fact's body chunks, then the
    /// pending save, then the fact, then the sent save. Every session save and every publish failure
    /// surfaces as <see cref="WorkerOutboxFailureException"/>, which the executor never swallows.</summary>
    private sealed class Outbox(ConversationCommand command, string tenantId,
        Func<WorkerSessionState, CancellationToken, Task> saveSessionAsync, IConversationProgressPublisher publisher)
    {
        private WorkerOutboxFailureException? _failure;

        public void ThrowIfFailed()
        {
            if (_failure is not null) throw _failure;
        }

        public Task SaveAsync(WorkerSessionState state, CancellationToken ct) => Guard(() => saveSessionAsync(state, ct));

        public async Task<WorkerSessionState> SendAsync(WorkerSessionState current, OutgoingFact fact, CancellationToken ct)
        {
            foreach (var body in fact.Bodies)
                await Guard(() => publisher.PublishBodyAsync(command.ConversationId, body, tenantId, ct));
            foreach (var chunk in fact.ContentChunks ?? [])
                await Guard(() => publisher.PublishContentChunkAsync(chunk, tenantId, ct));
            var pending = current with { PendingProgressJson = JsonSerializer.Serialize(fact.Fact, ConversationContractsJsonContext.Default.ConversationProgress) };
            await SaveAsync(pending, ct);
            await Guard(() => publisher.PublishAsync(fact.Fact, tenantId, ct));
            var sent = pending with { PendingProgressJson = null, NextProgressOrdinal = pending.NextProgressOrdinal + 1 };
            await SaveAsync(sent, ct);
            return sent;
        }

        /// <summary>Republishes a saved pending fact. Its chunks were sent before it was saved.</summary>
        public async Task<WorkerSessionState> FlushPendingAsync(WorkerSessionState session, CancellationToken ct)
        {
            var pending = JsonSerializer.Deserialize(session.PendingProgressJson!, ConversationContractsJsonContext.Default.ConversationProgress)
                ?? throw new InvalidOperationException("Pending progress deserialized to null.");
            await Guard(() => publisher.PublishAsync(pending, tenantId, ct));
            var sent = session with { PendingProgressJson = null, NextProgressOrdinal = session.NextProgressOrdinal + 1 };
            await SaveAsync(sent, ct);
            return sent;
        }

        private async Task Guard(Func<Task> action)
        {
            ThrowIfFailed();
            try { await action(); }
            catch (Exception exception) { throw _failure = new WorkerOutboxFailureException(exception); }
        }
    }

    /// <summary>Turns a command's <see cref="PipelineStepDelta"/> facts into batched live-only
    /// deltas. Any other trace fact first sends what is buffered, so a step's text always precedes
    /// its completed fact.</summary>
    private sealed class DeltaPublisher(ConversationCommand command, string tenantId,
        IConversationProgressPublisher publisher, ConversationDeltaBatcher batcher, ILogger logger)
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
            var progress = ConversationFacts.Delta(command, attempt, text);
            try
            {
                await publisher.PublishAsync(progress, tenantId, ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Dropped live delta '{EventId}' for command '{CommandId}': publish failed.",
                    progress.EventId, command.CommandId);
            }
        }
    }
}
