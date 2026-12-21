using System.Text.Json;
using ForgeMission.Runner.Contracts;

namespace ForgeMission.Runner.Tests;

/// <summary>The settlement fact uses the source-generated runner-contract context.</summary>
public sealed class RunContractsSerializationTests
{
    [Fact]
    public void Settlement_round_trips_and_its_token_is_run_and_segment()
    {
        var usage = new RunUsage(10, 20, 1.5, "claude-opus-5-5")
        {
            CacheCreationInputTokens = 300,
            CacheReadInputTokens = 4000,
        };
        var settlement = new RunSettlement(Guid.NewGuid(), "run-1", "0", "Forge", usage);

        var json = JsonSerializer.Serialize(settlement, RunContractsContext.Default.RunSettlement);

        Assert.Equal(settlement, JsonSerializer.Deserialize(json, RunContractsContext.Default.RunSettlement));
        Assert.Equal("run-1:0", RunSettlement.IdempotencyToken("run-1", "0"));
    }

    [Fact]
    public void Older_settlement_defaults_both_cache_counts_to_zero()
    {
        const string json = """
            {
              "MemberId":"174da6a3-1d42-4a26-8785-0c82be669c0e","RunId":"run-1","Segment":"0","MissionRef":"Forge",
              "Usage":{"InputTokens":10,"OutputTokens":20,"ComputeSeconds":1.5,"Model":"gpt-4o"}
            }
            """;

        var settlement = JsonSerializer.Deserialize(json, RunContractsContext.Default.RunSettlement);

        Assert.NotNull(settlement);
        Assert.Equal(10, settlement.Usage.InputTokens);
        Assert.Equal(0, settlement.Usage.CacheCreationInputTokens);
        Assert.Equal(0, settlement.Usage.CacheReadInputTokens);
    }
}
