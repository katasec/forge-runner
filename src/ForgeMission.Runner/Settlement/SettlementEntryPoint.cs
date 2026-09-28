using Azure.Identity;
using Azure.Messaging.ServiceBus;

namespace ForgeMission.Runner.Settlement;

/// <summary>
/// Wires settlement. <c>Settlement:FullyQualifiedNamespace</c> is the switch: when present, the
/// runner sends to <c>Settlement:QueueName</c> with its managed identity (the namespace has local
/// auth disabled, so there is no connection-string path); when absent, settlement is disabled and
/// a settled run logs an error instead.
/// </summary>
internal static class SettlementEntryPoint
{
    private const string SectionName = "Settlement";

    public static bool Add(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<RunSettlementReporter>();

        var fullyQualifiedNamespace = builder.Configuration[$"{SectionName}:FullyQualifiedNamespace"];
        if (string.IsNullOrWhiteSpace(fullyQualifiedNamespace))
        {
            Console.Error.WriteLine("Runner: settlement disabled (no Settlement:FullyQualifiedNamespace).");
            builder.Services.AddSingleton<IRunSettlementPublisher, DisabledRunSettlementPublisher>();
            return false;
        }

        var queueName = builder.Configuration[$"{SectionName}:QueueName"];
        if (string.IsNullOrWhiteSpace(queueName))
            throw new InvalidOperationException("Settlement:QueueName is required when Settlement:FullyQualifiedNamespace is set.");

        // Its own client: the queue entry point registers a ServiceBusClient singleton for a
        // different namespace, so this sender never goes through DI's ServiceBusClient.
        var sender = new ServiceBusClient(fullyQualifiedNamespace, new DefaultAzureCredential()).CreateSender(queueName);
        builder.Services.AddSingleton<IRunSettlementPublisher>(new ServiceBusRunSettlementPublisher(sender));
        Console.Error.WriteLine($"Runner: settlement enabled for queue '{queueName}'.");
        return true;
    }
}
