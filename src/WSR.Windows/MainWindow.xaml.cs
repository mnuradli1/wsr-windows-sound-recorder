using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Windows.ViewModels;

namespace WSR.Windows;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainViewModel(new WindowsAudioRecorder(), new ProviderAIService());
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;

        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        if (viewModel.Settings.WindowWidth >= MinWidth)
        {
            Width = viewModel.Settings.WindowWidth;
        }

        if (viewModel.Settings.WindowHeight >= MinHeight)
        {
            Height = viewModel.Settings.WindowHeight;
        }

        Width = Math.Min(Width, MaxWidth);
        Height = Math.Min(Height, MaxHeight);
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.SaveWindowBounds(Width, Height);
        }
    }

    private void RecordingItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem item || item.IsSelected)
        {
            return;
        }

        item.IsSelected = true;
        item.Focus();
    }
}
