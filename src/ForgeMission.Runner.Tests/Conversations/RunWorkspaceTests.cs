using System.Text.Json;
using ForgeMission.Core.Runtime;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.Runner.Tests.Conversations;

public sealed class RunWorkspaceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Output_filename_limit_counts_UTF8_bytes_independently_of_relative_path(bool tooLong)
    {
        var package = Conversations.GenericDurableMissionProcessorTests.Package();
        Assert.True(ForgeMission.Runner.Conversations.GenericDurableMissionExecutor.TryPackage(package, out var validated, out var reason), reason);
        using var workspace = await RunWorkspace.CreateAsync(new([], []), validated!, (_, _) => throw new InvalidOperationException(), default);
        var directory = workspace.ExecutionWorkspace!.GetStepOutputDirectory("filename-boundary", 1);
        Directory.CreateDirectory(directory);
        var name = new string('é', 64) + (tooLong ? "a" : "");
        Assert.Equal(tooLong ? 129 : 128, System.Text.Encoding.UTF8.GetByteCount(name));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(Path.GetRelativePath(workspace.Root, Path.Combine(directory, name))) < 256);
        await File.WriteAllBytesAsync(Path.Combine(directory, name), [1]);
        if (tooLong)
            await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.CollectStepOutputsAsync(Guid.NewGuid(), "filename-boundary", 1, default));
        else
            Assert.Equal(name, Assert.Single(await workspace.CollectStepOutputsAsync(Guid.NewGuid(), "filename-boundary", 1, default)).Artifact.FileName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Produced_files_register_for_later_exec_or_fail_before_exceeding_count(bool exceedCount)
    {
        const string source = "mission Durable(task) = { Reader }";
        const string markdown = "---\nname: Reader\nkind: exec\ncommand: python3\ninputKeys:\n  - task: string\noutputKeys:\n  - text: string\ninput: task\noutput: answer\nargs: [\"-c\", \"import json,sys; i=json.load(sys.stdin); print(json.dumps({'text':str(list(open(i['task'],'rb').read()))}))\"]\n---\nRead.";
        var expert = new DurableResolvedExpert("Reader", "inline", "experts/Reader/expert.md", "sha256:" +
            ConversationBodies.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(markdown)), markdown);
        var input = new DurableMissionPackageInput(1, "", source, "Durable", "task", [
            new(expert.Name, expert.LockSource, expert.LockPath, expert.LockHash, expert.ExpertMarkdown)]);
        var package = new DurableMissionPackage(1, DurableMissionPackageValidator.ComputeHash(input), source, "Durable", "task", [expert]);
        Assert.True(ForgeMission.Runner.Conversations.GenericDurableMissionExecutor.TryPackage(package, out var validated, out var reason), reason);
        using var workspace = await RunWorkspace.CreateAsync(new([], []), validated!, (_, _) => throw new InvalidOperationException(), default);
        var directory = workspace.ExecutionWorkspace!.GetStepOutputDirectory("earlier-step", 1);
        Directory.CreateDirectory(directory);
        for (var index = 0; index < (exceedCount ? 33 : 1); index++)
            await File.WriteAllBytesAsync(Path.Combine(directory, $"result{index}.bin"), [0, 255, 128]);
        if (exceedCount)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.CollectStepOutputsAsync(Guid.NewGuid(), "earlier-step", 1, default));
            Assert.Empty(workspace.ExecutionWorkspace.ArtifactPaths);
            return;
        }
        var output = Assert.Single(await workspace.CollectStepOutputsAsync(Guid.NewGuid(), "earlier-step", 1, default));
        workspace.RegisterOutput(output.Artifact);
        Assert.Equal(output.Artifact.Content!.Sha256, workspace.ExecutionWorkspace.ArtifactPaths[output.Artifact.RelativePath!]);
        var executor = new ForgeMission.Runner.Conversations.GenericDurableMissionExecutor(new Dictionary<string, IExpertRunner>());
        var result = await executor.RunAsync(validated!, new Dictionary<string, string> { ["task"] = output.Artifact.RelativePath! },
            workspace.ExecutionWorkspace, new ChatHistory([]), MissionHandsProfile.NoHands, (_, _) => Task.CompletedTask, default);
        Assert.Equal(MissionStatus.Pass, result.Status);
        using var outputJson = JsonDocument.Parse(result.Text);
        Assert.Equal("[0, 255, 128]", outputJson.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Durable_workspace_uses_verified_relative_paths_and_cleans_segment_files()
    {
        var bytes = new byte[] { 0, 255, 128 };
        var reference = new MissionContentReference(Guid.NewGuid(), bytes.Length, ConversationBodies.Sha256Hex(bytes),
            "application/pdf", MissionContentKind.Input);
        var inputs = new MissionNamedInputs([], new() { ["task"] = reference });
        var package = Conversations.GenericDurableMissionProcessorTests.Package();
        Assert.True(ForgeMission.Runner.Conversations.GenericDurableMissionExecutor.TryPackage(package, out var validated, out var reason), reason);
        var workspace = await RunWorkspace.CreateAsync(inputs, validated!, (_, _) => Task.FromResult(bytes), default);
        var root = workspace.Root;
        using (workspace)
        {
            Assert.Equal("inputs/task/content.pdf", workspace.ContextVars["task"]);
            Assert.Equal(reference.Sha256, workspace.ExecutionWorkspace!.ArtifactPaths["inputs/task/content.pdf"]);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(root, "inputs", "task", "content.pdf")));
            Assert.Equal(package.ResolvedExperts[0].ExpertMarkdown,
                await File.ReadAllTextAsync(Path.Combine(root, "experts", "Researcher", "expert.md")));
        }
        Assert.False(Directory.Exists(root));
    }
}
