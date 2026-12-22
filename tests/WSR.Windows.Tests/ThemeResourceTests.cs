using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Xml.Linq;
using WSR.Services.AI;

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

    [Fact]
    public void ImplicitTextBlock_DoesNotOverrideButtonForeground_AndInputsHaveThemedCaret()
    {
        var path = Path.Combine(RepositoryRoot(), "src", "WSR.Windows", "App.xaml");
        var document = XDocument.Load(path);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var implicitTextBlock = document
            .Descendants(presentation + "Style")
            .Single(element =>
                (string?)element.Attribute("TargetType") == "TextBlock" &&
                element.Attribute(xaml + "Key") is null);
        Assert.DoesNotContain(
            implicitTextBlock.Elements(presentation + "Setter"),
            setter => (string?)setter.Attribute("Property") == "Foreground");

        var buttonStyle = document
            .Descendants(presentation + "Style")
            .Single(element =>
                (string?)element.Attribute("TargetType") == "Button" &&
                element.Attribute(xaml + "Key") is null);
        var buttonPresenter = buttonStyle.Descendants(presentation + "ContentPresenter").Single();
        Assert.Equal("{TemplateBinding Foreground}", (string?)buttonPresenter.Attribute("TextElement.Foreground"));

        foreach (var targetType in new[] { "TextBox", "PasswordBox" })
        {
            var style = document
                .Descendants(presentation + "Style")
                .Single(element =>
                    (string?)element.Attribute("TargetType") == targetType &&
                    element.Attribute(xaml + "Key") is null);
            Assert.Contains(
                style.Elements(presentation + "Setter"),
                setter =>
                    (string?)setter.Attribute("Property") == "CaretBrush" &&
                    (string?)setter.Attribute("Value") == "{DynamicResource TextPrimaryBrush}");
        }
    }

    [Theory]
    [InlineData("Light.xaml")]
    [InlineData("Dark.xaml")]
    public void LightAndDarkThemes_MeetWcagAaContrastAcrossButtonsAndSurfaces(string themeFile)
    {
        var colors = ThemeHexColors(themeFile);

        AssertContrastAtLeast(themeFile, "PrimaryButtonForeground on PrimaryButton", colors["PrimaryButtonForegroundBrush"], colors["PrimaryButtonBrush"], 7.0);
        AssertContrastAtLeast(themeFile, "TextOnAccent on Accent", colors["TextOnAccentBrush"], colors["AccentBrush"], 4.5);
        AssertContrastAtLeast(themeFile, "TextOnAccent on Red (RecordButton)", colors["TextOnAccentBrush"], colors["RedBrush"], 4.5);
        AssertContrastAtLeast(themeFile, "TextPrimary on Window", colors["TextPrimaryBrush"], colors["WindowBrush"], 7.0);
        AssertContrastAtLeast(themeFile, "TextPrimary on CardSurface", colors["TextPrimaryBrush"], colors["CardSurfaceBrush"], 7.0);
        AssertContrastAtLeast(themeFile, "TextPrimary on InputSurface", colors["TextPrimaryBrush"], colors["InputSurfaceBrush"], 7.0);
        AssertContrastAtLeast(themeFile, "TextSecondary on CardSurface", colors["TextSecondaryBrush"], colors["CardSurfaceBrush"], 4.5);
        AssertContrastAtLeast(themeFile, "AccentText on AccentSoft", colors["AccentTextBrush"], colors["AccentSoftBrush"], 4.5);
    }

    [Fact]
    public void WhisperModelDescriptor_ToStringReturnsFriendlyDisplayName()
    {
        foreach (var model in WhisperModelManager.Catalog)
        {
            Assert.Equal(model.DisplayName, model.ToString());
            Assert.DoesNotContain("WhisperModelDescriptor", model.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CustomTabControlStyles_DoNotClipTabHeadersWithTabPanelItemMargin()
    {
        var path = Path.Combine(RepositoryRoot(), "src", "WSR.Windows", "App.xaml");
        var document = XDocument.Load(path);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        foreach (var styleKey in new[] { "UnderlineTabControl", "SidebarNavTabControl" })
        {
            var tabStyle = document
                .Descendants(presentation + "Style")
                .Single(e => (string?)e.Attribute(xaml + "Key") == styleKey);

            // WPF TabPanel subtracts Margin via GetDesiredSizeWithoutMargin and clips TabItem headers;
            // custom tab controls must use StackPanel IsItemsHost="True" and zero TabItem Margin.
            Assert.DoesNotContain(tabStyle.Descendants(presentation + "TabPanel"), _ => true);
            Assert.Contains(
                tabStyle.Descendants(presentation + "StackPanel"),
                sp => (string?)sp.Attribute("IsItemsHost") == "True");

            var itemStyle = tabStyle
                .Descendants(presentation + "Style")
                .Single(e => (string?)e.Attribute("TargetType") == "TabItem");
            var marginSetter = itemStyle
                .Elements(presentation + "Setter")
                .FirstOrDefault(s => (string?)s.Attribute("Property") == "Margin");
            Assert.True(
                marginSetter is null || (string?)marginSetter.Attribute("Value") == "0",
                $"{styleKey} TabItem Margin must be 0 to prevent clipped tab headers.");

            // WPF TabControlAutomationPeer requires PART_SelectedContentHost so tab content
            // stays visible to screen readers and Windows UI Automation.
            Assert.Contains(
                tabStyle.Descendants(presentation + "ContentPresenter"),
                cp => (string?)cp.Attribute(xaml + "Name") == "PART_SelectedContentHost");
        }
    }

    [Fact]
    public void RenderingConfiguration_PreventsBlankWhiteWindowAndPillShaderThrash()
    {
        var appCode = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "WSR.Windows", "App.xaml.cs"));
        Assert.Contains("RenderMode.SoftwareOnly", appCode, StringComparison.Ordinal);

        var mainWindowXaml = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "WSR.Windows", "MainWindow.xaml"));
        Assert.DoesNotContain("GlassFrameThickness=\"-1\"", mainWindowXaml, StringComparison.Ordinal);

        var pillXaml = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "WSR.Windows", "FloatingRecordingPillWindow.xaml"));
        Assert.DoesNotContain("DropShadowEffect", pillXaml, StringComparison.Ordinal);

        var appXaml = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "WSR.Windows", "App.xaml"));
        Assert.Contains("Foreground=\"{TemplateBinding Foreground}\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"CompactButton\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"ChipButton\"", appXaml, StringComparison.Ordinal);
    }

    private static Dictionary<string, System.Windows.Media.Color> ThemeHexColors(string fileName)
    {
        var path = Path.Combine(RepositoryRoot(), "src", "WSR.Windows", "Themes", fileName);
        var document = XDocument.Load(path);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var result = new Dictionary<string, System.Windows.Media.Color>(StringComparer.Ordinal);
        foreach (var element in document.Root!.Elements())
        {
            var key = (string?)element.Attribute(x + "Key");
            var hex = (string?)element.Attribute("Color");
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(hex) && hex.StartsWith('#'))
            {
                result[key] = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            }
        }

        return result;
    }

    private static void AssertContrastAtLeast(
        string theme,
        string pairName,
        System.Windows.Media.Color fg,
        System.Windows.Media.Color bg,
        double minimumRatio)
    {
        var l1 = RelativeLuminance(fg);
        var l2 = RelativeLuminance(bg);
        var ratio = (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
        Assert.True(
            ratio >= minimumRatio,
            $"[{theme}] {pairName} contrast ratio {ratio:0.00}:1 is below {minimumRatio:0.0}:1.");
    }

    private static double RelativeLuminance(System.Windows.Media.Color c)
    {
        static double Linear(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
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
