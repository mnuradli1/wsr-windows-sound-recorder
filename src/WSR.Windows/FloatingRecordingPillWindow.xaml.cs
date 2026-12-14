using System.Windows;
using System.Windows.Input;
using WSR.Windows.ViewModels;

namespace WSR.Windows;

public partial class FloatingRecordingPillWindow : Window
{
    public FloatingRecordingPillWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + Math.Max(16, (workArea.Width - ActualWidth) / 2);
        Top = workArea.Top + 14;
    }

    private void PillChrome_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch
            {
            }
        }
    }

    private void QuickBookmarkButton_Click(object sender, RoutedEventArgs e)
    {
        if (QuickNoteBar.Visibility == Visibility.Visible)
        {
            QuickNoteBar.Visibility = Visibility.Collapsed;
            return;
        }

        QuickNoteBar.Visibility = Visibility.Visible;
        QuickNoteBox.Clear();
        QuickNoteBox.Focus();
    }

    private void SaveQuickNote_Click(object sender, RoutedEventArgs e)
    {
        CommitQuickNote();
    }

    private void QuickNoteBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitQuickNote();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            QuickNoteBar.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
    }

    private void CommitQuickNote()
    {
        if (DataContext is MainViewModel vm)
        {
            var note = QuickNoteBox.Text?.Trim();
            vm.AddLiveBookmarkCommand.Execute(string.IsNullOrWhiteSpace(note) ? null : note);
        }

        QuickNoteBox.Clear();
        QuickNoteBar.Visibility = Visibility.Collapsed;
    }
}
