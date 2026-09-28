using System.Reflection;

namespace ForgeMission.Runner.Conversations;

/// <summary>The engine identity a saved continuation records: this runner build's informational
/// version, which carries the git SHA it was built from.</summary>
internal static class RunnerBuild
{
    public static string Version { get; } =
        typeof(RunnerBuild).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? throw new InvalidOperationException("The runner assembly carries no informational version.");
}
