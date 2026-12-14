using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using WSR.Core.Storage;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;

namespace WSR.Windows;

public partial class ActionItemsWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private readonly MainViewModel viewModel;
    private readonly Action<Guid> openRecordingCallback;
    private List<ActionItemRow> allRows = [];

    public ActionItemsWindow(MainViewModel viewModel, Action<Guid> openRecordingCallback)
    {
        this.viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        this.openRecordingCallback = openRecordingCallback ?? throw new ArgumentNullException(nameof(openRecordingCallback));
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyTitleBarTheme();
        LoadItems();
    }

    private void LoadItems()
    {
        var entries = ActionItemsTracker.LoadAll(viewModel.Library.AllRecordings);
        allRows = entries.Select(e => new ActionItemRow(e)).ToList();
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var hideCompleted = HideCompletedCheckBox.IsChecked == true;
        var visible = hideCompleted
            ? allRows.Where(r => !r.IsCompleted).ToList()
            : allRows;
        ActionItemsList.ItemsSource = new ObservableCollection<ActionItemRow>(visible);
        var openCount = allRows.Count(r => !r.IsCompleted);
        var doneCount = allRows.Count - openCount;
        SummaryCountText.Text = $"{openCount} open · {doneCount} completed across your meeting library";
        EmptyStateText.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FilterChanged(object sender, RoutedEventArgs e) => ApplyFilter();

    private void ItemCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.CheckBox { Tag: ActionItemRow row })
        {
            ActionItemsTracker.ToggleItem(row.Entry, row.IsCompleted);
            ApplyFilter();
        }
    }

    private void OpenRecording_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: ActionItemRow row })
        {
            openRecordingCallback(row.Entry.RecordingId);
            Close();
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => LoadItems();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void ApplyTitleBarTheme()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var useDark = ThemeService.IsDarkTheme ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
        }
        catch
        {
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private sealed class ActionItemRow(ActionItemEntry entry)
    {
        public ActionItemEntry Entry { get; } = entry;
        public string Text => Entry.Text;
        public bool IsCompleted { get; set; } = entry.IsCompleted;
        public string SourceMeta => $"{Entry.RecordingDisplayName} · {Entry.RecordedAt.LocalDateTime:g}";
    }
}
