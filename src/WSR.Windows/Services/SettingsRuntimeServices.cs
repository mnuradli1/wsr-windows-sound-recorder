using WSR.Core.Models;
using WSR.Services.AI;

namespace WSR.Windows.Services;

/// <summary>
/// Provides the process-internal API keys consumed by the AI services without
/// putting those secrets in observable view-model state, AppSettings, or the
/// process environment block (where child processes would inherit them).
/// </summary>
public interface IApiKeyEnvironment
{
    string? ReadApiKey(AIProvider provider);
    void SetApiKey(AIProvider provider, string? apiKey);
}

public sealed class ProcessApiKeyEnvironment : IApiKeyEnvironment
{
    private readonly ISecretProvider secretProvider;

    public ProcessApiKeyEnvironment(ISecretProvider? secretProvider = null)
    {
        this.secretProvider = secretProvider ?? new InMemorySecretProvider();
    }

    public ISecretProvider SecretProvider => secretProvider;

    public string? ReadApiKey(AIProvider provider)
    {
        return secretProvider.GetApiKey(provider);
    }

    public void SetApiKey(AIProvider provider, string? apiKey)
    {
        secretProvider.SetApiKey(provider, apiKey);
    }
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
