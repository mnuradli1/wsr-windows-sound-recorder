using System.Collections.Concurrent;
using WSR.Core.Models;

namespace WSR.Services.AI;

/// <summary>
/// Process-internal secret store for AI provider API keys. Keeps credentials in
/// managed memory instead of writing them into the process environment block
/// where child processes (such as an AI worker or updater) would inherit them.
/// </summary>
public interface ISecretProvider
{
    string? GetApiKey(AIProvider provider);
    void SetApiKey(AIProvider provider, string? apiKey);
}

public sealed class InMemorySecretProvider : ISecretProvider
{
    private readonly ConcurrentDictionary<AIProvider, string?> overrides = new();
    private readonly Func<string, string?> readExternalEnvironment;

    public InMemorySecretProvider(Func<string, string?>? readExternalEnvironment = null)
    {
        this.readExternalEnvironment = readExternalEnvironment ?? Environment.GetEnvironmentVariable;
    }

    public string? GetApiKey(AIProvider provider)
    {
        if (provider == AIProvider.LocalWhisper)
        {
            return "local";
        }

        if (overrides.TryGetValue(provider, out var value))
        {
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        var envName = EnvironmentVariableName(provider);
        var external = string.IsNullOrEmpty(envName) ? null : readExternalEnvironment(envName);
        return string.IsNullOrWhiteSpace(external) ? null : external;
    }

    public void SetApiKey(AIProvider provider, string? apiKey)
    {
        if (provider == AIProvider.LocalWhisper)
        {
            return;
        }

        // Storing null explicitly masks any launch-time environment variable
        // when the user clicks "Forget" in Settings, without mutating process env.
        overrides[provider] = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
    }

    public static string EnvironmentVariableName(AIProvider provider) => provider switch
    {
        AIProvider.ElevenLabs => "ELEVENLABS_API_KEY",
        AIProvider.OpenAI => "OPENAI_API_KEY",
        AIProvider.LocalWhisper => "",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
    };
}
