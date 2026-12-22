using System.Diagnostics;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.Core.Adapters;
using ForgeMission.Core.Manifest;
using ForgeMission.Core.Runtime;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Runner.Contracts;
using ForgeMission.Runner.Settlement;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ForgeMission.Runner.Conversations;

/// <summary>
/// The Service Bus SDK adapter for the <c>mission-command</c> queue, and — folded into the same
/// class per the locked design — its own dead-letter sub-queue. Both are session processors:
/// peek-lock, auto-complete false, one concurrent session and one concurrent call per session (a
/// single generic durable run per conversation at a time). Every message is classified first
/// (<see cref="ConversationCommandMessageClassifier"/>, Phase 43.16 Task 8c): unaddressable poison
/// input is completed with no session-state load, no <see cref="MissionCommandProcessor"/> call,
/// and no publish — proven by <see cref="ProcessCommandCoreAsync"/> taking session load/save as
/// injected delegates rather than touching the SDK session directly, so a test can prove they are
/// never invoked for poison input without needing a real <c>ProcessSessionMessageEventArgs</c>. All
/// other recovery/outbox decision logic lives in the SDK-independent
/// <see cref="MissionCommandProcessor"/>; this class only reads/writes the Service Bus session
/// state and completes messages.
/// </summary>
/// <remarks>A command whose bodies cannot be read from the Conversation Host is abandoned, not
/// completed, so the broker redelivers it (Phase 54 B10).</remarks>
public sealed class AzureServiceBusMissionCommandConsumer(
    ServiceBusClient client,
    ConversationServiceBusOptions options,
    IReadOnlyDictionary<string, ProviderProfile> profiles,
    Func<ProviderProfile, UsageAccumulator, IExpertRunner> buildRunner,
    IConversationProgressPublisher publisher,
    ConversationHostBodyReader bodies,
    RunSettlementReporter settlement,
    ILogger<AzureServiceBusMissionCommandConsumer> logger)
    : BackgroundService
{
    private readonly ConversationCommandDeadLetterHandler _deadLetterHandler = new(publisher);

    /// <summary>Stable text the runner's fault alert matches; change both together.</summary>
    internal const string FaultMessage =
        "Mission-command consumer faulted; durable commands are not being received until the runner restarts.";

    private ServiceBusSessionProcessor? _commandProcessor;
    private ServiceBusProcessor? _deadLetterProcessor;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await StartProcessorsAsync(stoppingToken);
            logger.LogInformation(
                "Mission-command session processor and dead-letter processor started for queue '{QueueName}'.",
                options.MissionCommandQueueName);
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // The runner's fault alert (forge-infra 500-app alerts.bicep) matches this exact text; it
            // is the only signal, because /health stays OK by design.
            logger.LogError(ex, FaultMessage);
        }
        finally
        {
            if (_commandProcessor is not null)
                await _commandProcessor.StopProcessingAsync(CancellationToken.None);
            if (_deadLetterProcessor is not null)
                await _deadLetterProcessor.StopProcessingAsync(CancellationToken.None);
        }
    }

    /// <summary>How long the one session slot waits for another command on the conversation it
    /// holds before it lets the next conversation in. Left unset, the SDK waits its 60 s try
    /// timeout, so a turn on another conversation queued up to a minute behind an idle session
    /// (Phase 53.8). Each command is a whole turn, so holding a finished session buys nothing.</summary>
    internal static readonly TimeSpan SessionIdleTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Peek-lock, no auto-complete, one session and one call at a time: a single generic
    /// durable run per conversation, and one conversation at a time on this runner.</summary>
    internal static ServiceBusSessionProcessorOptions CommandProcessorOptions() => new()
    {
        AutoCompleteMessages = false,
        ReceiveMode = ServiceBusReceiveMode.PeekLock,
        MaxConcurrentSessions = 1,
        MaxConcurrentCallsPerSession = 1,
        SessionIdleTimeout = SessionIdleTimeout,
    };

    private async Task StartProcessorsAsync(CancellationToken stoppingToken)
    {
        _commandProcessor = client.CreateSessionProcessor(options.MissionCommandQueueName, CommandProcessorOptions());
        _commandProcessor.ProcessMessageAsync += ProcessCommandAsync;
        _commandProcessor.ProcessErrorAsync += ProcessErrorAsync;

        // A plain (non-session) processor: the SDK's session processor options have no SubQueue
        // setting, and the dead-letter sub-queue of a session-enabled entity is not itself
        // session-enabled — a session receiver cannot target it at all. MaxConcurrentCalls = 1
        // keeps the one-at-a-time processing the rest of this pipeline relies on.
        _deadLetterProcessor = client.CreateProcessor(options.MissionCommandQueueName, new ServiceBusProcessorOptions
        {
            AutoCompleteMessages = false,
            ReceiveMode = ServiceBusReceiveMode.PeekLock,
            MaxConcurrentCalls = 1,
            SubQueue = SubQueue.DeadLetter,
        });
        _deadLetterProcessor.ProcessMessageAsync += ProcessDeadLetterAsync;
        _deadLetterProcessor.ProcessErrorAsync += ProcessErrorAsync;

        await _commandProcessor.StartProcessingAsync(stoppingToken);
        await _deadLetterProcessor.StartProcessingAsync(stoppingToken);
    }

    private async Task ProcessCommandAsync(ProcessSessionMessageEventArgs args)
    {
        var ct = args.CancellationToken;
        var disposition = await ProcessCommandCoreAsync(
            args.Message,
            loadSessionAsync: loadCt => LoadSessionStateAsync(args, loadCt),
            saveSessionAsync: (s, saveCt) => SaveSessionStateAsync(args, s, saveCt),
            ct);
        if (disposition == CommandDisposition.Abandon)
            await args.AbandonMessageAsync(args.Message, cancellationToken: ct);
        else
            await args.CompleteMessageAsync(args.Message, ct);
    }

    /// <summary>SDK-independent core: classify first, and only an addressable command ever touches
    /// session state or the processor. Internal + <c>InternalsVisibleTo</c> (Phase 43.16 Task 8c) so
    /// a test can pass a <paramref name="loadSessionAsync"/> that throws if ever invoked, proving
    /// structurally that unaddressable input short-circuits before any session-state touch — without
    /// needing an uninstantiable real <c>ProcessSessionMessageEventArgs</c>.</summary>
    internal async Task<CommandDisposition> ProcessCommandCoreAsync(
        ServiceBusReceivedMessage message,
        Func<CancellationToken, Task<WorkerSessionState?>> loadSessionAsync,
        Func<WorkerSessionState, CancellationToken, Task> saveSessionAsync,
        CancellationToken ct)
    {
        var classification = ConversationCommandMessageClassifier.Classify(message);
        if (classification is UnaddressableCommand unaddressable)
        {
            logger.LogError(
                "Command message '{MessageId}' is unaddressable ({Category}); completing without action.",
                message.MessageId, unaddressable.Category);
            return CommandDisposition.Complete;
        }

        var addressable = (AddressableCommand)classification;
        var session = await loadSessionAsync(ct);

        // Bind one usage-tracked runner for this segment and carry its model into settlement.
        var command = addressable.Command;
        var usage = new UsageAccumulator();
        var (package, packageReason, model, runners) = BindCommand(command.Launch?.Package, usage);
        var processor = new MissionCommandProcessor(runners, logger: logger);
        var clock = Stopwatch.StartNew();
        try
        {
            await processor.ProcessAsync(
                command, addressable.TenantId, session, package, packageReason,
                saveSessionAsync: saveSessionAsync,
                publisher: publisher,
                readBodyAsync: (reference, readCt) => bodies.ReadAsync(command.ConversationId, command.MemberId, reference, readCt),
                ct, readContentAsync: (reference, readCt) => bodies.ReadContentAsync(command.ConversationId, command.MemberId, reference, readCt));
        }
        catch (ConversationBodyReadException exception)
        {
            // Read before the provider boundary: nothing ran and nothing was saved, so the command
            // is retried as-is; there is no segment to settle (Phase 54 B10).
            logger.LogWarning(
                "Command '{MessageId}' abandoned for retry: body read failed ({Failure}).",
                message.MessageId, exception.Failure);
            return CommandDisposition.Abandon;
        }
        logger.LogInformation(
            "Processed command '{MessageId}' — {InputTokens}+{OutputTokens} tok",
            message.MessageId, usage.InputTokens, usage.OutputTokens);
        await SettleSegmentAsync(command, usage, clock.Elapsed, model);
        return CommandDisposition.Complete;
    }

    private (ValidatedDurableMissionPackage? Package, string? Reason, string? Model, IReadOnlyDictionary<string, IExpertRunner> Runners)
        BindCommand(DurableMissionPackage? input, UsageAccumulator usage)
    {
        var runners = new Dictionary<string, IExpertRunner>(StringComparer.Ordinal);
        if (!GenericDurableMissionExecutor.TryPackage(input, out var package, out var reason))
        {
            var defaultModel = input?.Selection is null ? profiles.GetValueOrDefault(DurableMissionPackageValidator.DefaultProviderProfile)?.Model : null;
            return (null, reason, defaultModel, runners);
        }

        if (DurableModelSelection.IsClientProvider(package!.Input.Selection?.Provider))
            return (package, null, null, runners);

        var alias = package.ProviderProfileNames.SingleOrDefault() ?? DurableMissionPackageValidator.DefaultProviderProfile;
        var profile = ResolveProfile(alias, package.Input.Selection);
        if (profile is null)
            return (null, "The mission's provider is not configured for hosted execution.", null, runners);

        runners.Add(alias, buildRunner(profile, usage));
        return (package, null, profile.Model, runners);
    }

    private ProviderProfile? ResolveProfile(string alias, DurableModelSelection? selection)
    {
        if (selection is null) return profiles.GetValueOrDefault(alias);

        var configured = profiles.Values.FirstOrDefault(profile => string.Equals(profile.Provider, selection.Provider, StringComparison.OrdinalIgnoreCase));
        return configured is null ? null : new ProviderProfile
        {
            Provider = configured.Provider,
            ApiKey = configured.ApiKey,
            Endpoint = configured.Endpoint,
            Model = selection.Model,
        };
    }

    /// <summary>Each command is one segment of its run (segment = command id), so a paused-then-
    /// resumed turn settles twice. The Host stamps every command with the conversation's owner
    /// (Phase 52.1 Task 5); a historic command with no member is logged as unsettled.</summary>
    private Task SettleSegmentAsync(ConversationCommand command, UsageAccumulator usage, TimeSpan elapsed, string? model) =>
        settlement.SettleAsync(
            memberId: command.MemberId,
            runId: (command.RunId ?? command.CommandId).ToString("N"),
            segment: command.CommandId.ToString("N"),
            missionRef: command.MissionRef,
            usage: new RunUsage(usage.InputTokens, usage.OutputTokens, elapsed.TotalSeconds, model)
            {
                CacheCreationInputTokens = usage.CacheCreationInputTokens,
                CacheReadInputTokens = usage.CacheReadInputTokens,
            });

    private async Task ProcessDeadLetterAsync(ProcessMessageEventArgs args)
    {
        var result = await _deadLetterHandler.HandleAsync(args.Message, args.CancellationToken);
        if (!result.WasAddressable)
            logger.LogError(
                "Command dead-letter message '{MessageId}' discarded as unaddressable: {Category}.",
                args.Message.MessageId, result.DiscardCategory);

        await args.CompleteMessageAsync(args.Message, args.CancellationToken);
    }

    private Task ProcessErrorAsync(ProcessErrorEventArgs args)
    {
        logger.LogError(args.Exception, "Mission-command session processor error from {ErrorSource}.", args.ErrorSource);
        return Task.CompletedTask;
    }

    private static async Task<WorkerSessionState?> LoadSessionStateAsync(ProcessSessionMessageEventArgs args, CancellationToken ct)
    {
        var state = await args.GetSessionStateAsync(ct);
        if (state is null || state.ToMemory().Length == 0)
            return null;
        return JsonSerializer.Deserialize(state.ToMemory().Span, WorkerSessionStateJsonContext.Default.WorkerSessionState);
    }

    private static Task SaveSessionStateAsync(ProcessSessionMessageEventArgs args, WorkerSessionState session, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(session, WorkerSessionStateJsonContext.Default.WorkerSessionState);
        return args.SetSessionStateAsync(new BinaryData(json), ct);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_commandProcessor is not null)
            await _commandProcessor.DisposeAsync();
        if (_deadLetterProcessor is not null)
            await _deadLetterProcessor.DisposeAsync();
        await base.StopAsync(cancellationToken);
    }
}

/// <summary>How the consumer settles a command message.</summary>
internal enum CommandDisposition
{
    Complete,
    Abandon,
}
