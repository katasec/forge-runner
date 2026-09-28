using ForgeMission.Core.Manifest;

namespace ForgeMission.Runner.Conversations;

/// <summary>One deployment-owned durable provider binding.  Package content never selects this binding;
/// durable packages carry no manifest, so every durable LLM step uses this profile.</summary>
public sealed class RunnerDefaultProviderOptions
{
    public string? DefaultProvider { get; init; }
    public string? DefaultModel { get; init; }
    public string? DefaultEndpoint { get; init; }
    public string? DefaultApiKey { get; init; }

    public ProviderProfile Profile()
    {
        if (string.IsNullOrWhiteSpace(DefaultProvider) || string.IsNullOrWhiteSpace(DefaultModel))
            throw new InvalidOperationException("ConversationWorker:DefaultProvider and ConversationWorker:DefaultModel are required.");
        return new ProviderProfile
        {
            Provider = DefaultProvider,
            Model = DefaultModel,
            Endpoint = DefaultEndpoint,
            ApiKey = DefaultApiKey,
        };
    }
}
