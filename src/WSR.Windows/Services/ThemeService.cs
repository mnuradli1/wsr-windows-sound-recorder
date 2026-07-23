using System.Windows;
using Microsoft.Win32;
using WSR.Core.Models;
using WpfApplication = System.Windows.Application;

namespace WSR.Windows.Services;

public static class ThemeService
{
    private const string ThemeDictionaryMarker = "WSRTheme";
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";

    public static AppThemePreference CurrentPreference { get; private set; } = AppThemePreference.System;
    public static bool IsDarkTheme { get; private set; }
    public static bool IsHighContrast { get; private set; }

    static ThemeService()
    {
        SystemParameters.StaticPropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SystemParameters.HighContrast))
            {
                Apply(CurrentPreference);
            }
        };
    }

    public static void Apply(AppThemePreference preference)
    {
        CurrentPreference = preference;
        IsHighContrast = SystemParameters.HighContrast;
        IsDarkTheme = preference == AppThemePreference.Dark
            || (preference == AppThemePreference.System && IsWindowsAppThemeDark());

        var application = WpfApplication.Current;
        if (application is null)
        {
            return;
        }

        var source = IsHighContrast
            ? new Uri("Themes/HighContrast.xaml", UriKind.Relative)
            : IsDarkTheme
                ? new Uri("Themes/Dark.xaml", UriKind.Relative)
                : new Uri("Themes/Light.xaml", UriKind.Relative);

        var dictionaries = application.Resources.MergedDictionaries;
        for (var index = dictionaries.Count - 1; index >= 0; index--)
        {
            if (IsThemeDictionary(dictionaries[index]))
            {
                dictionaries.RemoveAt(index);
            }
        }

        var themeDictionary = new ResourceDictionary { Source = source };
        themeDictionary[ThemeDictionaryMarker] = true;
        dictionaries.Insert(0, themeDictionary);
    }

    public static object Resource(string key)
    {
        return WpfApplication.Current?.TryFindResource(key) ?? DependencyProperty.UnsetValue;
    }

    private static bool IsWindowsAppThemeDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue(AppsUseLightThemeValue) is int value && value == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsThemeDictionary(ResourceDictionary dictionary)
    {
        if (dictionary.Contains(ThemeDictionaryMarker))
        {
            return true;
        }

        var source = dictionary.Source?.OriginalString ?? "";
        return source.Contains("Themes/Light.xaml", StringComparison.OrdinalIgnoreCase)
            || source.Contains("Themes/Dark.xaml", StringComparison.OrdinalIgnoreCase)
            || source.Contains("Themes/HighContrast.xaml", StringComparison.OrdinalIgnoreCase);
    }
}
