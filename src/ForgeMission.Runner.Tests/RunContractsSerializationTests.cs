using System.Text.Json;
using ForgeMission.Runner.Contracts;

namespace ForgeMission.Runner.Tests;

/// <summary>The one-shot run wire uses the source-generated runner-contract context.</summary>
public sealed class RunContractsSerializationTests
{
    [Fact]
    public void One_shot_request_round_trips_through_contracts_context()
    {
        var request = new RunRequest(
            MissionLabel: "vanilla",
            Goal: "Summarise the file",
            Vars: new Dictionary<string, string> { ["mode"] = "brief" },
            Policy: RunPolicy.Trusted,
            InputArtifacts: [new RunArtifact("a-1", "notes.txt", "text/plain", 12, "abc", "input")]);

        var json = JsonSerializer.Serialize(request, RunContractsContext.Default.RunRequest);
        var roundTripped = JsonSerializer.Deserialize(json, RunContractsContext.Default.RunRequest)!;

        Assert.Equal("vanilla", roundTripped.MissionLabel);
        Assert.Equal("brief", roundTripped.Vars!["mode"]);
        Assert.Equal("notes.txt", Assert.Single(roundTripped.InputArtifacts!).Name);
        Assert.DoesNotContain("history", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tools", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Removed_replay_fields_from_an_older_caller_are_ignored_not_honoured()
    {
        const string legacy = """
            {"missionLabel":"vanilla","goal":"hi","vars":null,"policy":"trusted",
             "history":[{"role":"user","content":[{"type":"text","text":"earlier"}]}],
             "tools":[{"name":"Read","description":"Read a file.","inputSchema":{}}]}
            """;

        var request = JsonSerializer.Deserialize(legacy, RunContractsContext.Default.RunRequest)!;

        Assert.Equal("hi", request.Goal);
        var json = JsonSerializer.Serialize(request, RunContractsContext.Default.RunRequest);
        Assert.DoesNotContain("earlier", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Read", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Response_carries_no_tool_use_slot()
    {
        var response = new RunResponse("answer", true, 1, 0, [], new RunUsage(1, 2, 0.1, "gpt"));

        var json = JsonSerializer.Serialize(response, RunContractsContext.Default.RunResponse);

        Assert.DoesNotContain("toolUse", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("answer", JsonSerializer.Deserialize(json, RunContractsContext.Default.RunResponse)!.AgentText);
    }

    [Fact]
    public void Billing_fields_round_trip_and_are_optional_for_older_callers()
    {
        var member = Guid.NewGuid();
        var request = new RunRequest("vanilla", "hi", null, RunPolicy.Trusted, MemberId: member, RunId: "client-token-1");

        var roundTripped = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(request, RunContractsContext.Default.RunRequest), RunContractsContext.Default.RunRequest)!;
        var older = JsonSerializer.Deserialize(
            """{"missionLabel":"vanilla","goal":"hi","vars":null,"policy":"trusted"}""", RunContractsContext.Default.RunRequest)!;

        Assert.Equal(member, roundTripped.MemberId);
        Assert.Equal("client-token-1", roundTripped.RunId);
        Assert.Null(older.MemberId);
        Assert.Null(older.RunId);
    }

    [Fact]
    public void Settlement_round_trips_and_its_token_is_run_and_segment()
    {
        var settlement = new RunSettlement(Guid.NewGuid(), "run-1", "0", "Forge", new RunUsage(10, 20, 1.5, "gpt-4o"));

        var json = JsonSerializer.Serialize(settlement, RunContractsContext.Default.RunSettlement);

        Assert.Equal(settlement, JsonSerializer.Deserialize(json, RunContractsContext.Default.RunSettlement));
        Assert.Equal("run-1:0", RunSettlement.IdempotencyToken("run-1", "0"));
    }
}
