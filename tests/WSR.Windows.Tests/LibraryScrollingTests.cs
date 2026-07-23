using System.IO;
using System.Xml.Linq;

namespace WSR.Windows.Tests;

public sealed class LibraryScrollingTests
{
    [Fact]
    public void FlatLibraryList_UsesNativeSelectionAndRecyclingPixelVirtualization()
    {
        var document = XDocument.Load(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "WSR.Windows",
            "MainWindow.xaml"));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var libraryList = document
            .Descendants(presentation + "ListBox")
            .Single(element => (string?)element.Attribute(xaml + "Name") == "LibraryList");

        Assert.Equal("{Binding Library.Recordings}", Attribute(libraryList, "ItemsSource"));
        Assert.Equal(
            "{Binding Library.SelectedRecording, Mode=TwoWay}",
            Attribute(libraryList, "SelectedItem"));
        Assert.Equal("Single", Attribute(libraryList, "SelectionMode"));
        Assert.Equal("LibraryList_SelectionChanged", Attribute(libraryList, "SelectionChanged"));
        Assert.Null(Attribute(libraryList, "IsEnabled"));
        Assert.Equal("True", Attribute(libraryList, "ScrollViewer.CanContentScroll"));
        Assert.Equal("False", Attribute(libraryList, "ScrollViewer.IsDeferredScrollingEnabled"));
        Assert.Equal("VerticalFirst", Attribute(libraryList, "ScrollViewer.PanningMode"));
        Assert.Equal("True", Attribute(libraryList, "VirtualizingPanel.IsVirtualizing"));
        Assert.Equal("Recycling", Attribute(libraryList, "VirtualizingPanel.VirtualizationMode"));
        Assert.Equal("Pixel", Attribute(libraryList, "VirtualizingPanel.ScrollUnit"));
        Assert.Equal("Page", Attribute(libraryList, "VirtualizingPanel.CacheLengthUnit"));
        Assert.Single(libraryList.Descendants(presentation + "VirtualizingStackPanel"));
        Assert.Empty(libraryList.Elements(presentation + "ListBox.GroupStyle"));

        Assert.DoesNotContain(
            document.Descendants(presentation + "CollectionViewSource"),
            element => (string?)element.Attribute(xaml + "Key") == "GroupedRecordings");

        var searchBox = document
            .Descendants(presentation + "TextBox")
            .Single(element => (string?)element.Attribute(xaml + "Name") == "LibrarySearchBox");
        Assert.Equal("LibrarySearchBox_PreviewKeyDown", Attribute(searchBox, "PreviewKeyDown"));

        var scrollViewer = libraryList
            .Descendants(presentation + "ScrollViewer")
            .Single(element => (string?)element.Attribute(xaml + "Name") == "LibraryScroll");

        Assert.Equal(
            "{TemplateBinding ScrollViewer.CanContentScroll}",
            Attribute(scrollViewer, "CanContentScroll"));
        Assert.Equal(
            "{TemplateBinding ScrollViewer.VerticalScrollBarVisibility}",
            Attribute(scrollViewer, "VerticalScrollBarVisibility"));
        Assert.Equal(
            "{TemplateBinding ScrollViewer.PanningMode}",
            Attribute(scrollViewer, "PanningMode"));
    }

    [Fact]
    public void TranscriptSegmentsGrid_IsBoundedAndVirtualized()
    {
        var document = XDocument.Load(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "WSR.Windows",
            "MainWindow.xaml"));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var segmentsGrid = document
            .Descendants(presentation + "DataGrid")
            .Single(element => (string?)element.Attribute(xaml + "Name") == "TranscriptSegmentsGrid");

        Assert.Equal("360", Attribute(segmentsGrid, "MaxHeight"));
        Assert.Equal("True", Attribute(segmentsGrid, "EnableRowVirtualization"));
        Assert.Equal("True", Attribute(segmentsGrid, "EnableColumnVirtualization"));
        Assert.Equal("Auto", Attribute(segmentsGrid, "ScrollViewer.VerticalScrollBarVisibility"));
        Assert.Equal("Disabled", Attribute(segmentsGrid, "ScrollViewer.HorizontalScrollBarVisibility"));
        Assert.Equal("True", Attribute(segmentsGrid, "ScrollViewer.CanContentScroll"));
        Assert.Equal("True", Attribute(segmentsGrid, "VirtualizingPanel.IsVirtualizing"));
        Assert.Equal("Recycling", Attribute(segmentsGrid, "VirtualizingPanel.VirtualizationMode"));
    }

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
