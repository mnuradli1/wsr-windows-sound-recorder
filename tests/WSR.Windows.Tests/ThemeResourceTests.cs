using System.IO;
using System.Xml.Linq;

namespace WSR.Windows.Tests;

public sealed class ThemeResourceTests
{
    [Fact]
    public void HighContrastTheme_ProvidesEveryApplicationThemeBrush()
    {
        var lightKeys = ResourceKeys("Light.xaml");
        var darkKeys = ResourceKeys("Dark.xaml");
        var highContrastKeys = ResourceKeys("HighContrast.xaml");

        Assert.Equal(lightKeys, darkKeys);
        Assert.Equal(lightKeys, highContrastKeys);
    }

    private static IReadOnlyList<string> ResourceKeys(string fileName)
    {
        var path = Path.Combine(RepositoryRoot(), "src", "WSR.Windows", "Themes", fileName);
        var document = XDocument.Load(path);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return document.Root!
            .Elements()
            .Select(element => (string?)element.Attribute(x + "Key"))
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => key!)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "wsr-windows-sound-recorder.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
               ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
