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
}
