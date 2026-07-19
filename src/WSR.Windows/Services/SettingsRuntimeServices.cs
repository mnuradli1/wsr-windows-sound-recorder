using WSR.Core.Models;

namespace WSR.Windows.Services;

/// <summary>
/// Provides the process-scoped API keys consumed by the AI services without
/// putting those secrets in observable view-model state or AppSettings.
/// </summary>
public interface IApiKeyEnvironment
{
    string? ReadApiKey(AIProvider provider);
    void SetApiKey(AIProvider provider, string? apiKey);
}

public sealed class ProcessApiKeyEnvironment : IApiKeyEnvironment
{
    public string? ReadApiKey(AIProvider provider)
    {
        return Environment.GetEnvironmentVariable(VariableName(provider));
    }

    public void SetApiKey(AIProvider provider, string? apiKey)
    {
        Environment.SetEnvironmentVariable(VariableName(provider), apiKey);
    }

    private static string VariableName(AIProvider provider) => provider switch
    {
        AIProvider.ElevenLabs => "ELEVENLABS_API_KEY",
        AIProvider.OpenAI => "OPENAI_API_KEY",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
    };
}

public interface ISettingsAppearanceService
{
    void ApplyTheme(AppThemePreference preference);
    void ApplyLanguage(AppLanguagePreference preference);
}

public sealed class WindowsSettingsAppearanceService : ISettingsAppearanceService
{
    public void ApplyTheme(AppThemePreference preference)
    {
        ThemeService.Apply(preference);
    }

    public void ApplyLanguage(AppLanguagePreference preference)
    {
        LocalizationService.Current.Apply(preference);
    }
}
