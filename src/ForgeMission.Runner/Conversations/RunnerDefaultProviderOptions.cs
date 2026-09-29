using ForgeMission.Core.Manifest;

namespace ForgeMission.Runner.Conversations;

/// <summary>The deployment-owned durable provider bindings. A package carries no manifest or
/// credential: an llm step without <c>using</c> runs on this <c>default</c> binding, and a step with
/// <c>using &lt;name&gt;</c> runs on the named binding read by <see cref="NamedProfile"/>.</summary>
public sealed class RunnerDefaultProviderOptions
{
    public string? DefaultProvider { get; init; }
    public string? DefaultModel { get; init; }
    public string? DefaultEndpoint { get; init; }
    public string? DefaultApiKey { get; init; }

    public ProviderProfile Profile()
    {
        if (string.IsNullOrWhiteSpace(DefaultProvider) || string.IsNullOrWhiteSpace(DefaultModel))
            throw new InvalidOperationException("Runner:DefaultProvider and Runner:DefaultModel are required.");
        return new ProviderProfile
        {
            Provider = DefaultProvider,
            Model = DefaultModel,
            Endpoint = DefaultEndpoint,
            ApiKey = DefaultApiKey,
        };
    }

    /// <summary>The binding for a Core-listed profile name, from
    /// <c>Runner:Profiles:&lt;name&gt;:{Provider,Model,ApiKey,Endpoint}</c>. Provider, model and key
    /// are required; Endpoint is optional.</summary>
    public static ProviderProfile NamedProfile(IConfiguration configuration, string name)
    {
        var prefix = $"Runner:Profiles:{name}";
        var profile = new ProviderProfile
        {
            Provider = configuration[$"{prefix}:Provider"] ?? string.Empty,
            Model = configuration[$"{prefix}:Model"] ?? string.Empty,
            Endpoint = configuration[$"{prefix}:Endpoint"],
            ApiKey = configuration[$"{prefix}:ApiKey"],
        };
        if (string.IsNullOrWhiteSpace(profile.Provider) || string.IsNullOrWhiteSpace(profile.Model) || string.IsNullOrWhiteSpace(profile.ApiKey))
            throw new InvalidOperationException($"{prefix}:Provider, {prefix}:Model and {prefix}:ApiKey are required.");
        return profile;
    }
}
