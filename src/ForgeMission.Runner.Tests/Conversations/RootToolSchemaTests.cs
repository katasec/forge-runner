using System.Text.Json;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Runner.Conversations;
using Microsoft.Extensions.AI;

namespace ForgeMission.Runner.Tests.Conversations;

// Phase 55 Task 1b: Anthropic rejects a tool without "type":"object", and Core's executors and
// Bob read file_path / content / old_string / new_string / command. Each declared root tool must
// carry a real schema requiring exactly those arguments.
public sealed class RootToolSchemaTests
{
    private static readonly Dictionary<string, string[]> RequiredByTool = new()
    {
        ["Read"] = ["file_path"],
        ["Write"] = ["file_path", "content"],
        ["Edit"] = ["file_path", "old_string", "new_string"],
        ["Bash"] = ["command"],
    };

    [Fact]
    public void No_hands_declares_no_tools() =>
        Assert.Null(GenericDurableMissionExecutor.RootTools(MissionHandsProfile.NoHands));

    [Theory]
    [InlineData(MissionHandsProfile.ProjectWorkspace, new[] { "Read", "Write", "Edit" })]
    [InlineData(MissionHandsProfile.ProjectWorkspaceAndTerminal, new[] { "Read", "Write", "Edit", "Bash" })]
    public void Each_declared_tool_has_an_object_schema_requiring_its_arguments(MissionHandsProfile profile, string[] names)
    {
        var tools = GenericDurableMissionExecutor.RootTools(profile)!.Cast<AIFunction>().ToList();

        Assert.Equal(names, tools.Select(tool => tool.Name));
        foreach (var tool in tools)
        {
            var schema = tool.JsonSchema;
            Assert.Equal("object", schema.GetProperty("type").GetString());
            var required = schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()).ToList();
            foreach (var argument in RequiredByTool[tool.Name])
                Assert.Contains(argument, required);
        }
    }
}
