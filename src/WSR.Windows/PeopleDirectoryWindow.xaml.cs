using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using WSR.Core.Storage;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;

namespace WSR.Windows;

public partial class PeopleDirectoryWindow : Window
{
    private sealed record PersonListRow(
        string Name,
        int MeetingCount,
        int OpenActionItemsCount,
        DateTimeOffset LastMetAt,
        string Subtitle,
        PersonDirectoryEntry Entry);

    private sealed record PersonMeetingRow(
        Guid RecordingId,
        string DisplayName,
        string MetaLine);

    private readonly List<PersonListRow> allRows;
    private readonly Action<Guid> onOpenRecording;

    public PeopleDirectoryWindow(MainViewModel viewModel, Action<Guid> onOpenRecording)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        this.onOpenRecording = onOpenRecording ?? throw new ArgumentNullException(nameof(onOpenRecording));
        InitializeComponent();

        var entries = viewModel.BuildPeopleDirectory();
        allRows = entries
            .Select(e =>
            {
                var lastMet = e.Meetings.Count > 0 ? e.Meetings.Max(m => m.StartedAt) : DateTimeOffset.Now;
                var tasksText = e.OpenActionItemsCount > 0 ? $" · {e.OpenActionItemsCount} open task(s)" : "";
                var subtitle = $"Last met {lastMet.ToLocalTime():dd MMM yyyy}{tasksText}";
                return new PersonListRow(e.Name, e.MeetingCount, e.OpenActionItemsCount, lastMet, subtitle, e);
            })
            .ToList();

        SummarySubtitleText.Text = allRows.Count == 0
            ? "No named speakers or attendees found yet. Transcribe meetings or add Attendees/Rename Speakers to populate this directory."
            : $"{allRows.Count} person(s) indexed across your meeting library.";

        ApplyFilter("");
        SourceInitialized += (_, _) => ApplyDarkTitleBar();
    }

    private void ApplyFilter(string query)
    {
        var trimmed = query?.Trim() ?? "";
        var filtered = string.IsNullOrWhiteSpace(trimmed)
            ? allRows
            : allRows.Where(r => r.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)).ToList();

        PeopleListBox.ItemsSource = filtered;
        if (filtered.Count > 0)
        {
            PeopleListBox.SelectedIndex = 0;
        }
        else
        {
            SelectedPersonTitle.Text = "No matching people";
            SelectedPersonStats.Text = "";
            PersonMeetingsList.ItemsSource = null;
        }
    }

    private void PeopleSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplyFilter(PeopleSearchBox.Text);
    }

    private void PeopleListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PeopleListBox.SelectedItem is not PersonListRow row)
        {
            return;
        }

        SelectedPersonTitle.Text = row.Name;
        SelectedPersonStats.Text = $"{row.MeetingCount} meeting(s) · {row.OpenActionItemsCount} open action item(s) · Last met {row.LastMetAt.ToLocalTime():g}";
        PersonMeetingsList.ItemsSource = row.Entry.Meetings
            .Select(m => new PersonMeetingRow(
                m.RecordingId,
                m.DisplayName,
                $"{m.StartedAt.ToLocalTime():dd MMM yyyy HH:mm}" +
                (m.OpenActionItemsCount > 0 ? $" · {m.OpenActionItemsCount} open task(s)" : "")))
            .ToList();
    }

    private void OpenMeetingButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: Guid recordingId })
        {
            OpenAndClose(recordingId);
        }
    }

    private void PersonMeetingsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (PersonMeetingsList.SelectedItem is PersonMeetingRow row)
        {
            OpenAndClose(row.RecordingId);
        }
    }

    private void OpenAndClose(Guid recordingId)
    {
        onOpenRecording(recordingId);
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void ApplyDarkTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var useDark = ThemeService.IsDarkTheme ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, 20, ref useDark, Marshal.SizeOf<int>());
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
