using System.IO;
using System.Xml.Linq;

namespace WSR.Windows.Tests;

public sealed class AccessibilityShellTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace Ui = "clr-namespace:WSR.Windows";

    [Fact]
    public void Library_ExposesKeyboardNavigationAndMeaningfulItemSemantics()
    {
        var document = LoadMainWindow();
        var window = document.Root!;
        Assert.Equal("MainWindow_PreviewKeyDown", Attribute(window, "PreviewKeyDown"));

        var list = NamedElement(document, "ListBox", "LibraryList");
        Assert.Equal("LibraryList_PreviewKeyDown", Attribute(list, "PreviewKeyDown"));
        Assert.Equal("{loc:Str RecordingHistory}", Attribute(list, "AutomationProperties.Name"));
        Assert.Equal("{loc:Str RecordingHistoryHelp}", Attribute(list, "AutomationProperties.HelpText"));

        var setters = list
            .Descendants(Presentation + "Setter")
            .Where(element => Attribute(element, "Property")?.StartsWith("AutomationProperties.", StringComparison.Ordinal) == true)
            .ToDictionary(element => Attribute(element, "Property") ?? "", element => Attribute(element, "Value"));
        Assert.Equal("{Binding DisplayName}", setters["AutomationProperties.Name"]);
        Assert.Equal(
            "{Binding StartedAt, Converter={StaticResource DateTimeDisplayConverter}}",
            setters["AutomationProperties.HelpText"]);
        Assert.Equal(
            "{Binding DurationSeconds, Converter={StaticResource DurationDisplayConverter}}",
            setters["AutomationProperties.ItemStatus"]);

        Assert.Contains(
            document.Descendants(Presentation + "MenuItem"),
            element => Attribute(element, "Header") == "{loc:Str RenameMenu}" &&
                       Attribute(element, "InputGestureText") == "F2");

        var search = NamedElement(document, "TextBox", "LibrarySearchBox");
        Assert.Equal("{loc:Str SearchRecordingsShortcut}", Attribute(search, "AutomationProperties.HelpText"));
    }

    [Fact]
    public void SettingsFlyout_HasInitialFocusEscapeAndCyclicTabNavigationHooks()
    {
        var document = LoadMainWindow();
        var popup = NamedElement(document, "Popup", "SettingsPopup");
        Assert.Equal("SettingsPopup_Opened", Attribute(popup, "Opened"));
        Assert.Equal("SettingsPopup_Closed", Attribute(popup, "Closed"));

        var panel = document
            .Descendants(Ui + "AccessibleGroupBorder")
            .Single(element => (string?)element.Attribute(Xaml + "Name") == "SettingsFlyoutPanel");
        Assert.Equal("SettingsFlyoutPanel_PreviewKeyDown", Attribute(panel, "PreviewKeyDown"));
        Assert.Equal("Cycle", Attribute(panel, "KeyboardNavigation.TabNavigation"));
        Assert.Equal("{loc:Str Settings}", Attribute(panel, "AutomationProperties.Name"));

        _ = NamedElement(document, "ComboBox", "ThemePreferenceBox");
        var codeBehind = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "WSR.Windows", "MainWindow.xaml.cs"));
        Assert.Contains("ThemePreferenceBox.Focus();", codeBehind, StringComparison.Ordinal);
        Assert.Contains("e.Key != Key.Escape", codeBehind, StringComparison.Ordinal);
        Assert.Contains("LibrarySearchBox.SelectAll();", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkspaceTabsAndTranscriptSegments_AreAccessibleAndCanonicalTextRemainsEditable()
    {
        var document = LoadMainWindow();
        var tabs = NamedElement(document, "TabControl", "WorkspaceTabs");
        Assert.Equal("{loc:Str RecordingWorkspace}", Attribute(tabs, "AutomationProperties.Name"));

        var tabItems = tabs.Elements(Presentation + "TabItem").ToList();
        Assert.Collection(
            tabItems,
            review => Assert.Equal("{loc:Str ReviewTabHelp}", Attribute(review, "AutomationProperties.HelpText")),
            notes => Assert.Equal("{loc:Str NotesTabHelp}", Attribute(notes, "AutomationProperties.HelpText")),
            export => Assert.Equal("{loc:Str ExportTabHelp}", Attribute(export, "AutomationProperties.HelpText")));

        Assert.All(
            tabItems.Select(item => item.Elements(Ui + "AccessibleGroupBorder").Single()),
            panel => Assert.NotNull(Attribute(panel, "AutomationProperties.Name")));
        Assert.Single(tabs.Descendants(Ui + "DecorativeItemsControl"));

        var segments = NamedElement(document, "DataGrid", "TranscriptSegmentsGrid");
        Assert.Equal("True", Attribute(segments, "IsReadOnly"));
        Assert.Equal(
            "{loc:Str TranscriptSegmentsReadOnlyHelp}",
            Attribute(segments, "AutomationProperties.HelpText"));
        Assert.All(
            segments.Descendants(Presentation + "DataGridTextColumn"),
            column => Assert.Contains("Mode=OneWay", Attribute(column, "Binding") ?? "", StringComparison.Ordinal));

        var transcript = document
            .Descendants(Presentation + "TextBox")
            .Single(element => Attribute(element, "AutomationProperties.Name") == "{loc:Str TranscriptText}");
        Assert.Null(Attribute(transcript, "IsReadOnly"));
        Assert.Equal(
            "{Binding TranscriptText, UpdateSourceTrigger=PropertyChanged}",
            Attribute(transcript, "Text"));
    }

    [Fact]
    public void StatusAndErrors_AreRealLiveRegionsWithDynamicNames()
    {
        var document = LoadMainWindow();
        var status = NamedElement(document, "TextBlock", "StatusLiveText");
        Assert.Equal("Polite", Attribute(status, "AutomationProperties.LiveSetting"));
        Assert.Equal("{Binding StatusMessage}", Attribute(status, "AutomationProperties.Name"));

        var error = NamedElement(document, "TextBlock", "ErrorLiveText");
        Assert.Equal("Assertive", Attribute(error, "AutomationProperties.LiveSetting"));
        Assert.Equal("{Binding ErrorBannerText}", Attribute(error, "AutomationProperties.Name"));

        var codeBehind = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "WSR.Windows", "MainWindow.xaml.cs"));
        Assert.Contains("AutomationEvents.LiveRegionChanged", codeBehind, StringComparison.Ordinal);
        Assert.Contains("nameof(MainViewModel.StatusMessage)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("nameof(MainViewModel.ErrorBannerText)", codeBehind, StringComparison.Ordinal);
    }

    private static XDocument LoadMainWindow() =>
        XDocument.Load(Path.Combine(FindRepositoryRoot(), "src", "WSR.Windows", "MainWindow.xaml"));

    private static XElement NamedElement(XDocument document, string elementName, string name) =>
        document
            .Descendants(Presentation + elementName)
            .Single(element => (string?)element.Attribute(Xaml + "Name") == name);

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
