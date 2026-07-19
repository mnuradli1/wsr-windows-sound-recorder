using System.ComponentModel;
using System.Globalization;
using System.Resources;
using WSR.Core.Models;

namespace WSR.Windows.Services;

public sealed class LocalizationService : INotifyPropertyChanged
{
    private static readonly CultureInfo SystemCulture = CultureInfo.CurrentCulture;
    private static readonly CultureInfo SystemUiCulture = CultureInfo.CurrentUICulture;
    private static readonly ResourceManager Resources = new(
        "WSR.Windows.Resources.Strings",
        typeof(LocalizationService).Assembly);

    private AppLanguagePreference preference = AppLanguagePreference.System;
    private CultureInfo culture = SystemUiCulture;

    private LocalizationService()
    {
    }

    public static LocalizationService Current { get; } = new();

    public AppLanguagePreference Preference => preference;

    public CultureInfo Culture => culture;

    public string this[string key] => Get(key);

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? CultureChanged;

    public string Get(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Resources.GetString(key, culture) ?? $"[{key}]";
    }

    public string Format(string key, params object?[] arguments)
    {
        return string.Format(culture, Get(key), arguments);
    }

    public void Apply(AppLanguagePreference value)
    {
        var nextCulture = value switch
        {
            AppLanguagePreference.English => CultureInfo.GetCultureInfo("en-US"),
            AppLanguagePreference.Indonesian => CultureInfo.GetCultureInfo("id-ID"),
            _ => SystemUiCulture
        };
        var nextFormattingCulture = value switch
        {
            AppLanguagePreference.English => CultureInfo.GetCultureInfo("en-US"),
            AppLanguagePreference.Indonesian => CultureInfo.GetCultureInfo("id-ID"),
            _ => SystemCulture
        };

        if (preference == value && string.Equals(culture.Name, nextCulture.Name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        preference = value;
        culture = nextCulture;
        CultureInfo.CurrentCulture = nextFormattingCulture;
        CultureInfo.CurrentUICulture = nextCulture;
        CultureInfo.DefaultThreadCurrentCulture = nextFormattingCulture;
        CultureInfo.DefaultThreadCurrentUICulture = nextCulture;

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Preference)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Culture)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        CultureChanged?.Invoke(this, EventArgs.Empty);
    }
}
