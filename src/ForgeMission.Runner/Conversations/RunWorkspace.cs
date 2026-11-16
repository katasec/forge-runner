using System.Collections.Concurrent;
using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using ForgeMission.Runner.Conversations;

namespace ForgeMission.Runner;

internal sealed class RunWorkspace : IDisposable
{
    private RunWorkspace(string root, Dictionary<string, string> contextVars)
    {
        Root = root;
        ContextVars = contextVars;
    }

    public string Root { get; }
    public Dictionary<string, string> ContextVars { get; }
    public PipelineExecutionWorkspace? ExecutionWorkspace { get; private init; }
    private int _outputCount;
    private long _outputBytes;

    public static async Task<RunWorkspace> CreateAsync(MissionNamedInputs inputs, ValidatedDurableMissionPackage package,
        Func<MissionContentReference, CancellationToken, Task<byte[]>> readContentAsync, CancellationToken ct)
    {
        var root = Path.Combine(Path.GetTempPath(), "forge-run", Guid.NewGuid().ToString("N"));
        var registry = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var workspace = new RunWorkspace(root, new(inputs.Strings, StringComparer.Ordinal))
            { ExecutionWorkspace = new PipelineExecutionWorkspace(root, registry) };
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "inputs"));
            Directory.CreateDirectory(Path.Combine(root, "outputs"));
            await StagePackageAsync(package, root, ct);
            foreach (var (name, reference) in inputs.Artifacts)
            {
                var extension = reference.ContentType switch
                { "image/png" => "png", "image/jpeg" => "jpg", "application/pdf" => "pdf", _ => "bin" };
                var relative = $"inputs/{name}/content.{extension}";
                var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                var bytes = await readContentAsync(reference, ct);
                if (bytes.LongLength != reference.ByteLength || ConversationBodies.Sha256Hex(bytes) != reference.Sha256)
                    throw new ConversationBodyReadException(ConversationBodyReadFailure.HashMismatch, "Input content does not match its reference.");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path, bytes, ct);
                workspace.ContextVars.Add(name, relative);
                if (!registry.TryAdd(relative, reference.Sha256))
                    throw new InvalidOperationException("Input content path is duplicated.");
            }
            return workspace;
        }
        catch { workspace.Dispose(); throw; }
    }

    public async Task<IReadOnlyList<(ConversationArtifactReference Artifact, byte[] Bytes)>> CollectStepOutputsAsync(
        Guid runId, string stepKey, int attempt, CancellationToken ct)
    {
        var directory = ExecutionWorkspace!.GetStepOutputDirectory(stepKey, attempt);
        var results = new List<(ConversationArtifactReference, byte[])>();
        if (!Directory.Exists(directory)) return results;
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(path);
            if (!IsRegularFile(info)) continue;
            if (_outputCount == 32 || info.Length > MissionContentLimits.MaxContentBytes - _outputBytes)
                throw new InvalidOperationException("Produced outputs exceed the 32-file or 100 MiB run limit.");
            var relative = Path.GetRelativePath(Root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (System.Text.Encoding.UTF8.GetByteCount(relative) > 256 || System.Text.Encoding.UTF8.GetByteCount(info.Name) > 128 ||
                info.Name.Any(c => c is '\\' or ':' || char.IsControl(c)))
                throw new InvalidOperationException("Produced output path is invalid.");
            await using var stream = File.OpenRead(path);
            var bytes = new byte[checked((int)info.Length)];
            await stream.ReadExactlyAsync(bytes, ct);
            if (stream.ReadByte() != -1) throw new IOException("Produced output changed while being collected.");
            var slot = "output/" + relative["outputs/".Length..];
            var content = new MissionContentReference(ConversationDeterministicIds.Body(runId, "mission-content/" + slot),
                bytes.LongLength, ConversationBodies.Sha256Hex(bytes), ContentTypeFor(path), MissionContentKind.Output);
            results.Add((new(content.ContentId.ToString("N"), content.ContentType, info.Name, content, relative), bytes));
            _outputCount++;
            _outputBytes += bytes.LongLength;
        }
        return results;
    }

    public void RegisterOutput(ConversationArtifactReference artifact) =>
        ((ConcurrentDictionary<string, string>)ExecutionWorkspace!.ArtifactPaths).AddOrUpdate(
            artifact.RelativePath!, artifact.Content!.Sha256, (_, previous) => previous == artifact.Content.Sha256
                ? previous : throw new InvalidOperationException("Produced output path has different content."));

    public void Dispose()
    {
        try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
        catch { /* best-effort scratch cleanup */ }
    }

    private static bool IsRegularFile(FileInfo info)
    {
        if (OperatingSystem.IsWindows())
            return (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
        if (LStat(info.FullName, out var status) != 0)
            throw new IOException("Could not inspect produced output file.", new System.ComponentModel.Win32Exception(
                System.Runtime.InteropServices.Marshal.GetLastPInvokeError()));
        var mode = OperatingSystem.IsMacOS() ? status.MacMode :
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64
                ? status.LinuxArm64Mode : status.LinuxX64Mode;
        return (mode & 0xf000) == 0x8000;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 256)]
    private struct NativeFileStatus
    {
        [System.Runtime.InteropServices.FieldOffset(4)] public ushort MacMode;
        [System.Runtime.InteropServices.FieldOffset(16)] public uint LinuxArm64Mode;
        [System.Runtime.InteropServices.FieldOffset(24)] public uint LinuxX64Mode;
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LStat(string path, out NativeFileStatus status);

    private static async Task StagePackageAsync(ValidatedDurableMissionPackage package, string root, CancellationToken ct)
    {
        foreach (var expert in package.Input.ResolvedExperts)
        {
            var directory = Path.Combine(root, "experts", expert.Name);
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "expert.md"), expert.ExpertMarkdown, ct);
        }
        foreach (var asset in package.Input.Assets ?? [])
        {
            var path = Path.Combine(root, asset.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, asset.Bytes, ct);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".txt" => "text/plain",
        ".pdf" => "application/pdf",
        ".json" => "application/json",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        _ => "application/octet-stream",
    };
}
