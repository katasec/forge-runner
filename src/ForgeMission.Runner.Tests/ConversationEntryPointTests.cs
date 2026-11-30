using System.Net;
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
/// startup on incomplete configuration, and — once running — can never stop the web host: /health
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
    [InlineData("http://conversation-host.internal")]
    [InlineData("https://conversation-host.internal/subpath")]
    [InlineData("https://user@conversation-host.internal")]
    [InlineData("https://conversation-host.internal/?q=test")]
    [InlineData("https://conversation-host.internal/#fragment")]
    public void Durable_runner_requires_an_absolute_https_host_origin(string? url)
    {
        var settings = EnabledSettings();
        settings["ConversationHostBaseUrl"] = url;

        var exception = Assert.Throws<InvalidOperationException>(() => ConversationEntryPoint.AddIfConfigured(Builder(settings)));
        Assert.Contains("ConversationHostBaseUrl", exception.Message);
    }

    [Theory]
    [InlineData(ConversationEntryPoint.HostAudienceKey, null)]
    [InlineData(ConversationEntryPoint.HostAudienceKey, "invalid")]
    [InlineData(ConversationEntryPoint.HostAudienceKey, "00000000-0000-0000-0000-000000000000")]
    [InlineData(ConversationEntryPoint.HostClientIdKey, null)]
    [InlineData(ConversationEntryPoint.HostClientIdKey, "invalid")]
    [InlineData(ConversationEntryPoint.HostClientIdKey, "00000000-0000-0000-0000-000000000000")]
    public void Durable_runner_requires_valid_workload_identity_guids(string setting, string? value)
    {
        var settings = EnabledSettings();
        settings[setting] = value;

        var exception = Assert.Throws<InvalidOperationException>(() => ConversationEntryPoint.AddIfConfigured(Builder(settings)));

        Assert.Contains(setting, exception.Message);
    }

    [Fact]
    public void Complete_settings_register_the_queue_consumer()
    {
        var builder = Builder(EnabledSettings());

        Assert.True(ConversationEntryPoint.AddIfConfigured(builder));
        Assert.Single(builder.Services, d => d.ServiceType == typeof(IHostedService));
    }

    [Fact]
    public async Task Runner_without_service_bus_settings_serves_health()
    {
        await using var factory = new RunnerFactory(new(), replaceClient: null);
        using var client = factory.CreateClient();

        Assert.Empty(factory.Services.GetServices<IHostedService>().OfType<AzureServiceBusMissionCommandConsumer>());
        await AssertHealthAnswersAsync(client);
    }

    [Fact]
    public async Task Queue_consumer_fault_does_not_stop_the_host_or_health()
    {
        var throwingClient = new ThrowingServiceBusClient();
        var settings = EnabledSettings();
        await using var factory = new RunnerFactory(settings, throwingClient);
        using var client = factory.CreateClient();

        Assert.Single(factory.Services.GetServices<IHostedService>().OfType<AzureServiceBusMissionCommandConsumer>());
        await throwingClient.Invoked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromMilliseconds(500)); // let the host observe the faulted ExecuteAsync

        var lifetime = factory.Services.GetRequiredService<IHostApplicationLifetime>();
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
        // The fault alert matches this exact error-level text (forge-infra 500-app alerts.bicep).
        Assert.Contains(factory.Logs.Errors, message => message == AzureServiceBusMissionCommandConsumer.FaultMessage);
        await AssertHealthAnswersAsync(client);
    }

    private static async Task AssertHealthAnswersAsync(HttpClient client) =>
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);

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
        ["ConversationHostBaseUrl"] = "https://conversation-host.internal",
        [ConversationEntryPoint.HostAudienceKey] = "22222222-2222-4222-8222-222222222222",
        [ConversationEntryPoint.HostClientIdKey] = "33333333-3333-4333-8333-333333333333",
    };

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
