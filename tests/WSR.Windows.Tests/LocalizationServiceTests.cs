using System.Collections;
using System.Globalization;
using System.IO;
using System.Resources;
using System.Text.RegularExpressions;
using WSR.Core.Models;
using WSR.Windows.Services;

namespace WSR.Windows.Tests;

[Collection("Localization")]
public sealed class LocalizationServiceTests
{
    private static readonly ResourceManager Resources = new(
        "WSR.Windows.Resources.Strings",
        typeof(LocalizationService).Assembly);

    [Fact]
    public void EnglishAndIndonesianResourcesResolveWithMatchingFormatArguments()
    {
        var service = LocalizationService.Current;
        var original = service.Preference;

        try
        {
            service.Apply(AppLanguagePreference.English);
            Assert.Equal("Settings", service.Get("Settings"));
            Assert.Contains("3", service.Format("RecoveryPrompt", 3));

            service.Apply(AppLanguagePreference.Indonesian);
            Assert.Equal("Pengaturan", service.Get("Settings"));
            Assert.Contains("3", service.Format("RecoveryPrompt", 3));
        }
        finally
        {
            service.Apply(original);
        }
    }

    [Fact]
    public void MissingResourceKeyIsVisibleInsteadOfSilentlyBlank()
    {
        Assert.Equal("[ResourceThatDoesNotExist]", LocalizationService.Current.Get("ResourceThatDoesNotExist"));
    }

    [Fact]
    public void EnglishAndIndonesianCatalogsHaveIdenticalKeysAndFormatArguments()
    {
        var english = ReadResources(CultureInfo.GetCultureInfo("en-US"));
        var indonesian = ReadResources(CultureInfo.GetCultureInfo("id-ID"));

        Assert.Equal(english.Keys.Order(), indonesian.Keys.Order());
        foreach (var key in english.Keys)
        {
            Assert.Equal(
                FormatArgumentIndexes(english[key]),
                FormatArgumentIndexes(indonesian[key]));
        }
    }

    [Fact]
    public void ViewModelAndXamlResourceReferencesExistInBothCatalogs()
    {
        var root = FindRepositoryRoot();
        var english = ReadResources(CultureInfo.GetCultureInfo("en-US"));
        var indonesian = ReadResources(CultureInfo.GetCultureInfo("id-ID"));
        var windowsSource = Path.Combine(root, "src", "WSR.Windows");
        var files = new[]
        {
            Path.Combine(windowsSource, "ViewModels", "MainViewModel.cs"),
            Path.Combine(windowsSource, "ViewModels", "PlaybackViewModel.cs"),
            Path.Combine(windowsSource, "ViewModels", "QueueViewModel.cs"),
            Path.Combine(windowsSource, "ViewModels", "RecordingSessionViewModel.cs"),
            Path.Combine(windowsSource, "ViewModels", "LibraryViewModel.cs"),
            Path.Combine(windowsSource, "ViewModels", "SettingsViewModel.cs"),
            Path.Combine(windowsSource, "UiConverters.cs"),
            Path.Combine(windowsSource, "MainWindow.xaml"),
            Path.Combine(windowsSource, "SettingsWindow.xaml")
        };
        var source = string.Join(Environment.NewLine, files.Select(File.ReadAllText));
        var codeSource = string.Join(
            Environment.NewLine,
            files.Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).Select(File.ReadAllText));
        var references = Regex.Matches(
                source,
                "(?:\\bL|\\bF|LocalizationService\\.Current\\.(?:Get|Format))\\(\\s*\\\"(?<key>[A-Za-z0-9]+)\\\"|\\{loc:Str\\s+(?<key>[A-Za-z0-9]+)\\}")
            .Select(match => match.Groups["key"].Value)
            .Concat(FindDynamicResourceKeyCandidates(codeSource))
            .ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(references);
        Assert.Empty(references.Except(english.Keys, StringComparer.Ordinal));
        Assert.Empty(references.Except(indonesian.Keys, StringComparer.Ordinal));
    }

    private static Dictionary<string, string> ReadResources(CultureInfo culture)
    {
        var set = Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: true)
            ?? throw new InvalidOperationException($"Resource catalog for {culture.Name} was not found.");
        return set.Cast<DictionaryEntry>().ToDictionary(
            entry => (string)entry.Key,
            entry => (string?)entry.Value ?? "",
            StringComparer.Ordinal);
    }

    private static string[] FormatArgumentIndexes(string value) => Regex.Matches(value, "\\{(?<index>\\d+)(?:[,}:])")
        .Select(match => match.Groups["index"].Value)
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static IEnumerable<string> FindDynamicResourceKeyCandidates(string source)
    {
        var knownNonResourceIdentifiers = new HashSet<string>(StringComparer.Ordinal)
        {
            "RecordingLibraryWorkspace",
            "TranscriptionJobs",
            "TranscriptionQueueService",
            "BorderBrushMuted",
            "KB",
            "MB",
            "GB",
            "TB"
        };

        return Regex.Matches(source, "\\\"(?<key>[A-Z][A-Za-z0-9]+)\\\"")
            .Select(match => match.Groups["key"].Value)
            .Where(key => !key.EndsWith("Brush", StringComparison.Ordinal))
            .Where(key => !knownNonResourceIdentifiers.Contains(key));
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "wsr-windows-sound-recorder.sln")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate the WSR repository root.");
    }
}
