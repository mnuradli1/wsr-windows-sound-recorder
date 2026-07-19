using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;

namespace WSR.Windows.Tests;

public sealed class CaptureLayoutTests
{
    [Fact]
    public void RecordingTimer_ReservesSpaceForHoursAndScalesOnlyWhenNecessary()
    {
        var root = FindRepositoryRoot();
        var document = XDocument.Load(Path.Combine(root, "src", "WSR.Windows", "MainWindow.xaml"));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var timerColumn = NamedElement(document, presentation, xaml, "ColumnDefinition", "CaptureTimerColumn");
        Assert.Equal("224", Attribute(timerColumn, "Width"));

        var timerViewbox = NamedElement(document, presentation, xaml, "Viewbox", "CaptureTimerViewbox");
        Assert.Equal("208", Attribute(timerViewbox, "MaxWidth"));
        Assert.Equal("Uniform", Attribute(timerViewbox, "Stretch"));
        Assert.Equal("DownOnly", Attribute(timerViewbox, "StretchDirection"));

        var timerText = NamedElement(document, presentation, xaml, "TextBlock", "CaptureTimerText");
        Assert.Equal("40", Attribute(timerText, "FontSize"));
        Assert.Equal("Center", Attribute(timerText, "TextAlignment"));
        Assert.Equal("NoWrap", Attribute(timerText, "TextWrapping"));

        var codeBehind = File.ReadAllText(Path.Combine(root, "src", "WSR.Windows", "MainWindow.xaml.cs"));
        Assert.Contains(
            "CaptureTimerColumn.Width = new GridLength(compact ? 140 : 224);",
            codeBehind,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TwoDigitHourTimer_FitsAtFullConfiguredFontSize()
    {
        var timer = new FormattedText(
            "99:59:59",
            CultureInfo.GetCultureInfo("en-US"),
            FlowDirection.LeftToRight,
            new Typeface(
                new FontFamily("Cascadia Mono, Consolas"),
                FontStyles.Normal,
                FontWeights.SemiBold,
                FontStretches.Normal),
            emSize: 40,
            Brushes.White,
            pixelsPerDip: 1);

        Assert.True(
            timer.WidthIncludingTrailingWhitespace <= 208,
            $"The full HH:MM:SS timer needs {timer.WidthIncludingTrailingWhitespace:0.##} px.");
    }

    private static XElement NamedElement(
        XDocument document,
        XNamespace presentation,
        XNamespace xaml,
        string elementName,
        string name) =>
        document
            .Descendants(presentation + elementName)
            .Single(element => (string?)element.Attribute(xaml + "Name") == name);

    private static string? Attribute(XElement element, string name) =>
        (string?)element.Attribute(name);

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
