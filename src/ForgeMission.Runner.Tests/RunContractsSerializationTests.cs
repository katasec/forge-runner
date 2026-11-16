using System.Text.Json;
using ForgeMission.Runner.Contracts;

namespace ForgeMission.Runner.Tests;

/// <summary>The settlement fact uses the source-generated runner-contract context.</summary>
public sealed class RunContractsSerializationTests
{
    [Fact]
    public void Settlement_round_trips_and_its_token_is_run_and_segment()
    {
        var settlement = new RunSettlement(Guid.NewGuid(), "run-1", "0", "Forge", new RunUsage(10, 20, 1.5, "gpt-4o"));

        var json = JsonSerializer.Serialize(settlement, RunContractsContext.Default.RunSettlement);

        Assert.Equal(settlement, JsonSerializer.Deserialize(json, RunContractsContext.Default.RunSettlement));
        Assert.Equal("run-1:0", RunSettlement.IdempotencyToken("run-1", "0"));
    }
}
