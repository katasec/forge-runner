using System.Net;
using System.Net.Http.Json;
using Azure.Messaging.ServiceBus;
using ForgeMission.Runner.Conversations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ForgeMission.Runner.Tests;

/// <summary>
/// The durable queue entry point is enabled only by a mission-command listen credential, fails
/// startup on incomplete configuration, and — once running — can never stop the web host: /run
/// keeps answering after a fault escapes the queue consumer.
/// </summary>
public sealed class ConversationEntryPointTests
{
    // Syntactically valid, never contacted: the throwing client below replaces it in the host test,
    // and the gating tests never start a host.
    private const string FakeConnection =
        "Endpoint=sb://forge-runner-test.invalid/;SharedAccessKeyName=test;SharedAccessKey=dGVzdA==";

    [Fact]
    public void Absent_service_bus_settings_leave_the_runner_http_only()
    {
        var builder = Builder([]);

        Assert.False(ConversationEntryPoint.AddIfConfigured(builder));
        Assert.DoesNotContain(builder.Services, d => d.ServiceType == typeof(IHostedService));
    }

    [Fact]
    public void Listen_without_progress_send_fails_startup()
    {
        var builder = Builder(new()
        {
            ["ConversationServiceBus:MissionCommandListenConnectionString"] = FakeConnection,
            ["Runner:DefaultProvider"] = "openai",
            ["Runner:DefaultModel"] = "gpt-4o",
        });

        var exception = Assert.Throws<InvalidOperationException>(() => ConversationEntryPoint.AddIfConfigured(builder));
        Assert.Contains("ProgressSend", exception.Message);
    }

    [Fact]
    public void Service_bus_without_default_provider_fails_startup()
    {
        var builder = Builder(new()
        {
            ["ConversationServiceBus:MissionCommandListenConnectionString"] = FakeConnection,
            ["ConversationServiceBus:ProgressSendConnectionString"] = FakeConnection,
        });

        var exception = Assert.Throws<InvalidOperationException>(() => ConversationEntryPoint.AddIfConfigured(builder));
        Assert.Contains("Runner:DefaultProvider", exception.Message);
    }

    [Fact]
    public void Service_bus_without_the_anthropic_profile_fails_startup()
    {
        var settings = EnabledSettings();
        settings.Remove("Runner:Profiles:anthropic:ApiKey");

        var exception = Assert.Throws<InvalidOperationException>(() => ConversationEntryPoint.AddIfConfigured(Builder(settings)));
        Assert.Contains("Runner:Profiles:anthropic:ApiKey", exception.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("conversation-host.internal")]
    [InlineData("ftp://conversation-host.internal")]
    public void Service_bus_without_a_valid_conversation_host_url_fails_startup(string? url)
    {
        var settings = EnabledSettings();
        settings["ConversationHostBaseUrl"] = url;

        var exception = Assert.Throws<InvalidOperationException>(() => ConversationEntryPoint.AddIfConfigured(Builder(settings)));
        Assert.Contains("ConversationHostBaseUrl", exception.Message);
    }

    [Fact]
    public void Complete_settings_register_the_queue_consumer()
    {
        var builder = Builder(EnabledSettings());

        Assert.True(ConversationEntryPoint.AddIfConfigured(builder));
        Assert.Single(builder.Services, d => d.ServiceType == typeof(IHostedService));
    }

    [Fact]
    public async Task Runner_without_service_bus_settings_serves_run()
    {
        await using var factory = new RunnerFactory(new() { ["MissionFile"] = MissingMission() }, replaceClient: null);
        using var client = factory.CreateClient();

        Assert.Empty(factory.Services.GetServices<IHostedService>().OfType<AzureServiceBusMissionCommandConsumer>());
        await AssertRunAnswersAsync(client);
    }

    [Fact]
    public async Task Queue_consumer_fault_does_not_stop_the_host_or_run()
    {
        var throwingClient = new ThrowingServiceBusClient();
        var settings = EnabledSettings();
        settings["MissionFile"] = MissingMission();
        await using var factory = new RunnerFactory(settings, throwingClient);
        using var client = factory.CreateClient();

        Assert.Single(factory.Services.GetServices<IHostedService>().OfType<AzureServiceBusMissionCommandConsumer>());
        await throwingClient.Invoked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromMilliseconds(500)); // let the host observe the faulted ExecuteAsync

        var lifetime = factory.Services.GetRequiredService<IHostApplicationLifetime>();
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
        // The fault alert matches this exact error-level text (forge-infra 500-app alerts.bicep).
        Assert.Contains(factory.Logs.Errors, message => message == AzureServiceBusMissionCommandConsumer.FaultMessage);
        await AssertRunAnswersAsync(client);
    }

    private static async Task AssertRunAnswersAsync(HttpClient client)
    {
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        // No missions are loaded in these hosts, so a live /run answers 404 for the unknown label.
        var run = await client.PostAsJsonAsync("/run", new { missionLabel = "NotLoaded", goal = "hello" });
        Assert.Equal(HttpStatusCode.NotFound, run.StatusCode);
    }

    private static Dictionary<string, string?> EnabledSettings() => new()
    {
        ["ConversationServiceBus:MissionCommandListenConnectionString"] = FakeConnection,
        ["ConversationServiceBus:ProgressSendConnectionString"] = FakeConnection,
        ["Runner:DefaultProvider"] = "openai",
        ["Runner:DefaultModel"] = "gpt-4o",
        ["Runner:DefaultApiKey"] = "test-only",
        ["Runner:Profiles:anthropic:Provider"] = "anthropic",
        ["Runner:Profiles:anthropic:Model"] = "claude-haiku-4-5-20251001",
        ["Runner:Profiles:anthropic:ApiKey"] = "test-only",
        ["ConversationHostBaseUrl"] = "http://conversation-host.internal",
    };

    // A missing MissionFile makes the registry load zero missions — no OCI pull, no provider key.
    private static string MissingMission()
        => Path.Combine(Path.GetTempPath(), $"forge-runner-no-mission-{Guid.NewGuid():N}", "mission.mcl");

    private static WebApplicationBuilder Builder(Dictionary<string, string?> settings)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.AddInMemoryCollection(settings);
        return builder;
    }

    private sealed class RunnerFactory(Dictionary<string, string?> settings, ServiceBusClient? replaceClient)
        : WebApplicationFactory<Program>
    {
        public ErrorLogCapture Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            foreach (var (key, value) in settings)
                builder.UseSetting(key, value);
            builder.ConfigureLogging(logging => logging.AddProvider(Logs));
            if (replaceClient is not null)
                builder.ConfigureTestServices(services => services.AddSingleton(replaceClient));
        }
    }

    /// <summary>Fails inside the consumer's ExecuteAsync — an exception escaping the queue entry
    /// point at runtime, after startup configuration was accepted.</summary>
    private sealed class ThrowingServiceBusClient : ServiceBusClient
    {
        public TaskCompletionSource Invoked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ServiceBusSessionProcessor CreateSessionProcessor(string queueName, ServiceBusSessionProcessorOptions? options = null)
        {
            Invoked.TrySetResult();
            throw new InvalidOperationException("Simulated Service Bus runtime fault.");
        }
    }

    /// <summary>Records every error-level message the host logs.</summary>
    private sealed class ErrorLogCapture : ILoggerProvider
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Errors { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Capture(Errors);

        public void Dispose()
        {
        }

        private sealed class Capture(System.Collections.Concurrent.ConcurrentQueue<string> errors) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                    errors.Enqueue(formatter(state, exception));
            }
        }
    }
}
