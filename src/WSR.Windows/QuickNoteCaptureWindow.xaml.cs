using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using WSR.Core.Storage;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;

namespace WSR.Windows;

public partial class QuickNoteCaptureWindow : Window
{
    private readonly MainViewModel viewModel;

    public QuickNoteCaptureWindow(MainViewModel viewModel)
    {
        this.viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();

        var folders = viewModel.Library.AvailableFolders
            .Where(f => !string.Equals(f, NoteMarkdownHelper.AllFoldersFilter, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (folders.Count == 0)
        {
            folders.AddRange(NoteMarkdownHelper.DefaultFolders);
        }

        FolderComboBox.ItemsSource = folders;
        FolderComboBox.Text = viewModel.Library.IsAllFoldersSelected
            ? "Inbox"
            : viewModel.Library.SelectedFolderFilter;

        SourceInitialized += (_, _) => ApplyDarkTitleBar();
        Loaded += (_, _) =>
        {
            Activate();
            QuickNoteTextBox.Focus();
        };
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            _ = SaveAndCloseAsync();
        }
    }

    private void QuickNoteTextBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Tab) || Keyboard.Modifiers != ModifierKeys.None)
        {
            return;
        }

        var text = QuickNoteTextBox.Text ?? "";
        var caret = QuickNoteTextBox.CaretIndex;
        if (NoteMarkdownHelper.TryExpandTrailingSlashCommand(
                text,
                caret,
                null,
                DateTimeOffset.Now,
                out var updatedText,
                out var updatedCaret))
        {
            QuickNoteTextBox.Text = updatedText;
            QuickNoteTextBox.CaretIndex = Math.Clamp(updatedCaret, 0, updatedText.Length);
            e.Handled = true;
        }
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        await SaveAndCloseAsync();
    }

    private async Task SaveAndCloseAsync()
    {
        var body = QuickNoteTextBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(body))
        {
            StatusHintText.Text = "Type a note before saving.";
            QuickNoteTextBox.Focus();
            return;
        }

        SaveQuickNoteButton.IsEnabled = false;
        try
        {
            var folder = FolderComboBox.Text?.Trim();
            var tags = TagsTextBox.Text?.Trim();
            var appendToDaily = TargetDailyRadio.IsChecked == true;
            var saved = await viewModel.QuickCaptureNoteAsync(body, folder, tags, appendToDaily);
            if (saved is not null)
            {
                DialogResult = true;
                Close();
            }
        }
        finally
        {
            SaveQuickNoteButton.IsEnabled = true;
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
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
