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

    [Fact]
    public void TextInputTemplates_DoNotDoubleApplyPaddingToContentHosts()
    {
        var path = Path.Combine(RepositoryRoot(), "src", "WSR.Windows", "App.xaml");
        var document = XDocument.Load(path);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var style = document
            .Descendants(presentation + "Style")
            .Single(element =>
                (string?)element.Attribute("TargetType") == "TextBox" &&
                element.Attribute(xaml + "Key") is null);

        Assert.Contains(
            style.Elements(presentation + "Setter"),
            element =>
                (string?)element.Attribute("Property") == "VerticalContentAlignment" &&
                (string?)element.Attribute("Value") == "Center");

        var contentHost = style
            .Descendants(presentation + "ScrollViewer")
            .Single(element => (string?)element.Attribute(xaml + "Name") == "PART_ContentHost");
        Assert.Equal("Stretch", (string?)contentHost.Attribute("VerticalAlignment"));
        Assert.Null(contentHost.Attribute("Margin"));

        var multilineTrigger = style
            .Descendants(presentation + "Trigger")
            .Single(element =>
                (string?)element.Attribute("Property") == "AcceptsReturn" &&
                (string?)element.Attribute("Value") == "True");
        Assert.Contains(
            multilineTrigger.Elements(presentation + "Setter"),
            element =>
                (string?)element.Attribute("Property") == "VerticalContentAlignment" &&
                (string?)element.Attribute("Value") == "Top");

        var passwordStyle = document
            .Descendants(presentation + "Style")
            .Single(element =>
                (string?)element.Attribute("TargetType") == "PasswordBox" &&
                element.Attribute(xaml + "Key") is null);
        Assert.Contains(
            passwordStyle.Elements(presentation + "Setter"),
            element =>
                (string?)element.Attribute("Property") == "VerticalContentAlignment" &&
                (string?)element.Attribute("Value") == "Center");

        var passwordContentHost = passwordStyle
            .Descendants(presentation + "ScrollViewer")
            .Single(element => (string?)element.Attribute(xaml + "Name") == "PART_ContentHost");
        Assert.Equal("Stretch", (string?)passwordContentHost.Attribute("VerticalAlignment"));
        Assert.Null(passwordContentHost.Attribute("Margin"));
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
