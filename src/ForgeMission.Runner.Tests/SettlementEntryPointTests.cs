using ForgeMission.Runner.Settlement;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;

namespace ForgeMission.Runner.Tests;

/// <summary>Settlement is switched on by its namespace setting and fails startup when half
/// configured.</summary>
public sealed class SettlementEntryPointTests
{
    [Fact]
    public void Absent_namespace_disables_settlement()
    {
        var builder = Builder([]);

        Assert.False(SettlementEntryPoint.Add(builder));
        Assert.Contains(builder.Services, d => d.ImplementationType == typeof(DisabledRunSettlementPublisher));
    }

    [Fact]
    public void Namespace_without_queue_fails_startup()
    {
        var builder = Builder(new() { ["Settlement:FullyQualifiedNamespace"] = "sb-test.servicebus.windows.net" });

        var exception = Assert.Throws<InvalidOperationException>(() => SettlementEntryPoint.Add(builder));
        Assert.Contains("Settlement:QueueName", exception.Message);
    }

    [Fact]
    public void Complete_settings_enable_the_service_bus_publisher()
    {
        var builder = Builder(new()
        {
            ["Settlement:FullyQualifiedNamespace"] = "sb-test.servicebus.windows.net",
            ["Settlement:QueueName"] = "private-run-settlement",
        });

        Assert.True(SettlementEntryPoint.Add(builder));
        Assert.Contains(builder.Services, d =>
            d.ServiceType == typeof(IRunSettlementPublisher) && d.ImplementationInstance is ServiceBusRunSettlementPublisher);
    }

    private static WebApplicationBuilder Builder(Dictionary<string, string?> settings)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.AddInMemoryCollection(settings);
        return builder;
    }
}
