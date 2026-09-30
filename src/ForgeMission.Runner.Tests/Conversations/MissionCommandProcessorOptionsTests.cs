using Azure.Messaging.ServiceBus;
using ForgeMission.Runner.Conversations;

namespace ForgeMission.Runner.Tests.Conversations;

// Phase 53.8: with the SDK's default session idle timeout (60 s) the single session slot sat on a
// finished conversation, and a turn on another conversation waited up to a minute to start.
public sealed class MissionCommandProcessorOptionsTests
{
    [Fact]
    public void CommandProcessor_ReleasesAnIdleSessionWithinSeconds()
    {
        var options = AzureServiceBusMissionCommandConsumer.CommandProcessorOptions();

        Assert.NotNull(options.SessionIdleTimeout);
        Assert.True(options.SessionIdleTimeout <= TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void CommandProcessor_ProcessesOneCommandAtATime()
    {
        var options = AzureServiceBusMissionCommandConsumer.CommandProcessorOptions();

        Assert.Equal(1, options.MaxConcurrentSessions);
        Assert.Equal(1, options.MaxConcurrentCallsPerSession);
        Assert.False(options.AutoCompleteMessages);
        Assert.Equal(ServiceBusReceiveMode.PeekLock, options.ReceiveMode);
    }
}
