using System.Net;
using ForgeMission.Runner.Settlement;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeMission.Runner.Tests;

/// <summary>Settlement is switched on by its namespace setting, fails startup when half
/// configured, and a /v1 call with a forged, malformed member header is refused.</summary>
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

    [Fact]
    public async Task Door_call_with_a_malformed_member_header_is_rejected()
    {
        await using var factory = new RunnerFactory();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages")
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(MemberIdHeader.Name, "not-a-guid");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static WebApplicationBuilder Builder(Dictionary<string, string?> settings)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.AddInMemoryCollection(settings);
        return builder;
    }

    private sealed class RunnerFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.UseSetting("MissionFile",
                Path.Combine(Path.GetTempPath(), $"forge-runner-no-mission-{Guid.NewGuid():N}", "mission.mcl"));
    }
}
