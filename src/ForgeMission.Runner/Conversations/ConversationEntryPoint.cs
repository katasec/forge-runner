using Azure.Identity;
using Azure.Messaging.ServiceBus;
using ForgeMission.Core.Manifest;
using ForgeMission.Core.Runtime;

namespace ForgeMission.Runner.Conversations;

/// <summary>
/// The durable queue entry point: consumes <c>mission-command</c> and publishes
/// <c>conversation-progress</c> for the Conversation Host (moved from the former Conversation
/// Worker's composition). It is a second thin entry point beside HTTP <c>/run</c> into the same
/// engine, and it is registered only when this deployment was given a mission-command listen
/// credential — the credential's presence is the switch, not a separate setting.
/// </summary>
internal static class ConversationEntryPoint
{
    private const string SectionName = "ConversationServiceBus";

    /// <summary>Returns whether the entry point was registered. Incomplete Service Bus or
    /// provider-profile configuration fails startup; absent configuration leaves the runner
    /// HTTP-only.</summary>
    public static bool AddIfConfigured(WebApplicationBuilder builder)
    {
        var serviceBusOptions = builder.Configuration.GetSection(SectionName).Get<ConversationServiceBusOptions>()
            ?? new ConversationServiceBusOptions();
        if (!IsConfigured(serviceBusOptions))
        {
            Console.Error.WriteLine("Runner: durable conversation entry point disabled (no ConversationServiceBus listen credential).");
            return false;
        }

        // The runner constructs only the mission-command Listen and conversation-progress Send
        // directions — the opposite two directions are the Conversation Host's alone.
        serviceBusOptions.ValidateDirection(serviceBusOptions.MissionCommandListenConnectionString, "MissionCommandListen");
        serviceBusOptions.ValidateDirection(serviceBusOptions.ProgressSendConnectionString, "ProgressSend");
        builder.Services.AddSingleton(serviceBusOptions);

        var profiles = ReadProfiles(builder.Configuration);

        var commandListenClient = BuildServiceBusClient(
            serviceBusOptions.MissionCommandListenConnectionString, serviceBusOptions.FullyQualifiedNamespace);
        builder.Services.AddSingleton(commandListenClient);

        var progressSendClient = BuildServiceBusClient(
            serviceBusOptions.ProgressSendConnectionString, serviceBusOptions.FullyQualifiedNamespace);
        var progressSender = progressSendClient.CreateSender(serviceBusOptions.ProgressQueueName);
        builder.Services.AddSingleton(progressSender);
        builder.Services.AddSingleton<IConversationProgressPublisher, AzureServiceBusConversationProgressPublisher>();

        ContainRuntimeFaults(builder.Services);
        builder.Services.AddHostedService(sp => new AzureServiceBusMissionCommandConsumer(
            sp.GetRequiredService<ServiceBusClient>(),
            sp.GetRequiredService<ConversationServiceBusOptions>(),
            profiles,
            RunnerExpertRunnerFactory.Build,
            sp.GetRequiredService<IConversationProgressPublisher>(),
            sp.GetRequiredService<Settlement.RunSettlementReporter>(),
            sp.GetRequiredService<ILogger<AzureServiceBusMissionCommandConsumer>>()));

        Console.Error.WriteLine(
            $"Runner: durable conversation entry point enabled for queue '{serviceBusOptions.MissionCommandQueueName}'.");
        return true;
    }

    private static bool IsConfigured(ConversationServiceBusOptions options)
        => !string.IsNullOrWhiteSpace(options.MissionCommandListenConnectionString)
           || !string.IsNullOrWhiteSpace(options.FullyQualifiedNamespace);

    /// <summary>The <c>default</c> profile plus one binding for every name Core lets a durable step
    /// select. A missing binding fails startup, so an admitted package always finds its profile.</summary>
    private static IReadOnlyDictionary<string, ProviderProfile> ReadProfiles(IConfiguration configuration)
    {
        var profiles = new Dictionary<string, ProviderProfile>(StringComparer.Ordinal)
        {
            [DurableMissionPackageValidator.DefaultProviderProfile] = ReadDefaultProvider(configuration).Profile(),
        };
        foreach (var name in DurableMissionPackageValidator.ProviderProfiles)
            profiles[name] = RunnerDefaultProviderOptions.NamedProfile(configuration, name);
        return profiles;
    }

    private static RunnerDefaultProviderOptions ReadDefaultProvider(IConfiguration configuration) => new()
    {
        DefaultProvider = configuration["Runner:DefaultProvider"],
        DefaultModel = configuration["Runner:DefaultModel"],
        DefaultEndpoint = configuration["Runner:DefaultEndpoint"],
        DefaultApiKey = configuration["Runner:DefaultApiKey"],
    };

    // A runtime queue fault must never stop the web host or take down /run: the host logs a
    // faulted background service and keeps serving. Service Bus processor faults already surface
    // through the consumer's ProcessErrorAsync (logged; the SDK retries); this contains anything
    // that escapes ExecuteAsync itself. Startup configuration errors still fail fast above.
    private static void ContainRuntimeFaults(IServiceCollection services)
        => services.Configure<HostOptions>(options =>
            options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);

    // Selects exactly one credential path per direction, mirroring ConversationHost's Program.cs: a
    // scoped connection string (Kind/Azurite), otherwise FullyQualifiedNamespace with
    // DefaultAzureCredential (production managed identity). ValidateDirection above already guarantees
    // whichever path is selected here is complete.
    private static ServiceBusClient BuildServiceBusClient(string? scopedConnectionString, string? fullyQualifiedNamespace)
        => !string.IsNullOrWhiteSpace(scopedConnectionString)
            ? new ServiceBusClient(scopedConnectionString)
            : new ServiceBusClient(fullyQualifiedNamespace!, new DefaultAzureCredential());
}
