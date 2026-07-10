using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Windows.ViewModels;

namespace WSR.Windows;

public partial class MainWindow : Window
{
    private MainViewModel? attachedViewModel;
    private bool? lastCompactLayout;
    private Border? draggingTrimHandle;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainViewModel(new WindowsAudioRecorder(), new ProviderAIService());
        Loaded += OnLoaded;
        SizeChanged += OnWindowSizeChanged;
        Closing += OnClosing;
        StateChanged += OnWindowStateChanged;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        // Maximized windows extend past the screen edge by the resize border; pad the content back in.
        RootLayout.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
    }

    private void CaptionMinimize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void CaptionMaximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CaptionClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;

        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        AttachViewModel(viewModel);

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
        ApplyResponsiveLayout();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.SaveWindowBounds(Width, Height);
            viewModel.Dispose();
        }

        AttachViewModel(null);
    }

    private void AttachViewModel(MainViewModel? viewModel)
    {
        if (ReferenceEquals(attachedViewModel, viewModel))
        {
            return;
        }

        if (attachedViewModel is not null)
        {
            attachedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        attachedViewModel = viewModel;
        if (attachedViewModel is not null)
        {
            attachedViewModel.PropertyChanged += OnViewModelPropertyChanged;
            Dispatcher.BeginInvoke(UpdateWaveformMarkers, DispatcherPriority.Background);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.PlaybackPositionSeconds)
            or nameof(MainViewModel.SelectedRecording)
            or nameof(MainViewModel.TrimStartSeconds)
            or nameof(MainViewModel.TrimEndSeconds)
            or nameof(MainViewModel.SelectedRecordingDurationSeconds)
            or nameof(MainViewModel.HasActiveTrim))
        {
            Dispatcher.BeginInvoke(UpdateWaveformMarkers, DispatcherPriority.Background);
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

    private void ProviderKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox passwordBox && DataContext is MainViewModel viewModel)
        {
            viewModel.ApiKeyDraft = passwordBox.Password;
        }
    }

    private void ProviderKeyUseButton_Click(object sender, RoutedEventArgs e)
    {
        Dispatcher.BeginInvoke(() => ProviderKeyBox.Clear(), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void LibraryMoreButton_Click(object sender, RoutedEventArgs e)
    {
        OpenButtonContextMenu(sender);
    }

    private void SelectedMoreButton_Click(object sender, RoutedEventArgs e)
    {
        OpenButtonContextMenu(sender);
    }

    private void TranscribePrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel || viewModel.HasApiKeyForSelectedProvider)
        {
            return;
        }

        SettingsToggle.IsChecked = true;
        Dispatcher.BeginInvoke(() => ProviderKeyBox.Focus(), DispatcherPriority.Loaded);
    }

    private static void OpenButtonContextMenu(object sender)
    {
        if (sender is not System.Windows.Controls.Button { ContextMenu: { } menu } button)
        {
            return;
        }

        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void SettingsPopup_Opened(object sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(ApplyResponsiveLayout, DispatcherPriority.Loaded);
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout();
    }

    private void PositionSettingsPopup(double settingsFlyoutWidth)
    {
        SettingsPopup.HorizontalOffset = -(settingsFlyoutWidth - SettingsToggle.ActualWidth);
        SettingsPopup.VerticalOffset = 6;
    }

    private void ApplyResponsiveLayout()
    {
        var availableWidth = ActualWidth > 0 ? ActualWidth : Width;
        if (availableWidth <= 0)
        {
            return;
        }

        var compact = availableWidth < 1320;

        // Only reset the library width when the breakpoint actually flips,
        // so a user-dragged splitter width survives ordinary window resizes.
        if (lastCompactLayout != compact)
        {
            LibraryColumn.Width = new GridLength(compact ? 320 : 360);
            lastCompactLayout = compact;
        }

        var settingsFlyoutWidth = compact ? 420 : 520;
        SettingsFlyoutPanel.Width = settingsFlyoutWidth;
        var settingsMaxHeight = compact ? 360 : 520;

        CaptureSourceColumn.Width = new GridLength(compact ? 220 : 240);
        CaptureMetersColumn.Width = new GridLength(1, GridUnitType.Star);
        CaptureTimerColumn.Width = new GridLength(compact ? 140 : 160);
        CaptureControlsColumn.Width = new GridLength(150);
        CaptureStatusColumn.Width = GridLength.Auto;

        if (compact)
        {
            Grid.SetRow(CaptureSourcePanel, 0);
            Grid.SetColumn(CaptureSourcePanel, 0);
            Grid.SetColumnSpan(CaptureSourcePanel, 1);
            CaptureSourcePanel.Margin = new Thickness(0);

            Grid.SetRow(CaptureMetersPanel, 0);
            Grid.SetColumn(CaptureMetersPanel, 1);
            Grid.SetColumnSpan(CaptureMetersPanel, 4);
            CaptureMetersPanel.Margin = new Thickness(20, 0, 0, 0);

            Grid.SetRow(CaptureTimerPanel, 1);
            Grid.SetColumn(CaptureTimerPanel, 0);
            CaptureTimerPanel.Margin = new Thickness(0, 16, 0, 0);
            CaptureTimerPanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;

            Grid.SetRow(CaptureControlsPanel, 1);
            Grid.SetColumn(CaptureControlsPanel, 1);
            CaptureControlsPanel.Margin = new Thickness(20, 16, 0, 0);
            CaptureControlsPanel.Width = 150;
            CaptureControlsPanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;

            Grid.SetRow(CaptureStatusPanel, 2);
            Grid.SetColumn(CaptureStatusPanel, 0);
            Grid.SetColumnSpan(CaptureStatusPanel, 5);
            CaptureStatusPanel.Margin = new Thickness(0, 12, 0, 0);
            CaptureStatusPanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
            CaptureStatusPanel.Orientation = System.Windows.Controls.Orientation.Horizontal;

            SelectedHeaderActionsColumn.Width = new GridLength(0);
            Grid.SetRow(SelectedHeaderActionsGrid, 1);
            Grid.SetColumn(SelectedHeaderActionsGrid, 0);
            Grid.SetColumnSpan(SelectedHeaderActionsGrid, 2);
            SelectedHeaderActionsGrid.Margin = new Thickness(0, 12, 0, 0);

            ExportControlsColumn.Width = new GridLength(1, GridUnitType.Star);
            ExportPreviewColumn.Width = new GridLength(0);
            Grid.SetRow(ExportPreviewPanel, 1);
            Grid.SetColumn(ExportPreviewPanel, 0);
            Grid.SetColumnSpan(ExportPreviewPanel, 2);
            ExportPreviewPanel.Margin = new Thickness(0, 14, 0, 0);
        }
        else
        {
            Grid.SetRow(CaptureSourcePanel, 0);
            Grid.SetColumn(CaptureSourcePanel, 0);
            Grid.SetColumnSpan(CaptureSourcePanel, 1);
            CaptureSourcePanel.Margin = new Thickness(0);

            Grid.SetRow(CaptureMetersPanel, 0);
            Grid.SetColumn(CaptureMetersPanel, 1);
            Grid.SetColumnSpan(CaptureMetersPanel, 1);
            CaptureMetersPanel.Margin = new Thickness(20, 0, 0, 0);

            Grid.SetRow(CaptureTimerPanel, 0);
            Grid.SetColumn(CaptureTimerPanel, 2);
            CaptureTimerPanel.Margin = new Thickness(16, 0, 0, 0);
            CaptureTimerPanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;

            Grid.SetRow(CaptureControlsPanel, 0);
            Grid.SetColumn(CaptureControlsPanel, 3);
            CaptureControlsPanel.Margin = new Thickness(16, 0, 0, 0);
            CaptureControlsPanel.Width = double.NaN;
            CaptureControlsPanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;

            Grid.SetRow(CaptureStatusPanel, 0);
            Grid.SetColumn(CaptureStatusPanel, 4);
            Grid.SetColumnSpan(CaptureStatusPanel, 1);
            CaptureStatusPanel.Margin = new Thickness(16, 0, 0, 0);
            CaptureStatusPanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            CaptureStatusPanel.Orientation = System.Windows.Controls.Orientation.Vertical;

            SelectedHeaderActionsColumn.Width = new GridLength(336);
            Grid.SetRow(SelectedHeaderActionsGrid, 0);
            Grid.SetColumn(SelectedHeaderActionsGrid, 1);
            Grid.SetColumnSpan(SelectedHeaderActionsGrid, 1);
            SelectedHeaderActionsGrid.Margin = new Thickness(18, 0, 0, 0);

            ExportControlsColumn.Width = new GridLength(340);
            ExportPreviewColumn.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(ExportPreviewPanel, 0);
            Grid.SetColumn(ExportPreviewPanel, 1);
            Grid.SetColumnSpan(ExportPreviewPanel, 1);
            ExportPreviewPanel.Margin = new Thickness(18, 0, 0, 0);
        }

        if (SettingsPopup.IsOpen)
        {
            UpdateLayout();
        }

        var settingsButtonTop = SettingsToggle.IsLoaded ? SettingsToggle.TranslatePoint(new System.Windows.Point(0, 0), RootLayout).Y : 0;
        var availableBelow = Math.Max(320, ActualHeight - settingsButtonTop - SettingsToggle.ActualHeight - 24);
        SettingsFlyoutPanel.MaxHeight = Math.Max(320, Math.Min(settingsMaxHeight, Math.Min(SystemParameters.WorkArea.Height - 160, availableBelow)));
        PositionSettingsPopup(settingsFlyoutWidth);
    }

    private void WaveformHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateWaveformMarkers();
    }

    private void TrimHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not System.Windows.Controls.Border handle)
        {
            return;
        }

        draggingTrimHandle = handle;
        handle.CaptureMouse();
        e.Handled = true;
    }

    private void TrimHandle_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (draggingTrimHandle is null || DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var duration = viewModel.SelectedRecordingDurationSeconds;
        var width = WaveformHost.ActualWidth;
        if (duration <= 0 || width <= 0)
        {
            return;
        }

        var seconds = Math.Clamp(e.GetPosition(WaveformHost).X / width, 0, 1) * duration;
        if (ReferenceEquals(draggingTrimHandle, TrimStartHandle))
        {
            viewModel.TrimStartSeconds = Math.Round(Math.Clamp(seconds, 0, Math.Max(0, viewModel.TrimEndSeconds - 0.1)), 2);
        }
        else
        {
            viewModel.TrimEndSeconds = Math.Round(Math.Clamp(seconds, viewModel.TrimStartSeconds + 0.1, duration), 2);
        }

        e.Handled = true;
    }

    private void TrimHandle_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (draggingTrimHandle is null)
        {
            return;
        }

        draggingTrimHandle.ReleaseMouseCapture();
        draggingTrimHandle = null;
        e.Handled = true;
    }

    private void UpdateWaveformMarkers()
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var width = WaveformHost.ActualWidth;
        var height = Math.Max(24, WaveformHost.ActualHeight);
        var duration = viewModel.SelectedRecordingDurationSeconds;
        var canShow = width > 0 && duration > 0;

        WaveformPlayhead.Visibility = canShow ? Visibility.Visible : Visibility.Collapsed;
        if (!canShow)
        {
            return;
        }

        WaveformPlayhead.Height = height;
        TrimStartHandle.Height = height;
        TrimEndHandle.Height = height;

        var playheadLeft = PositionForSeconds(viewModel.PlaybackPositionSeconds, duration, width, WaveformPlayhead.Width);
        var trimStartLeft = PositionForSeconds(viewModel.TrimStartSeconds, duration, width, TrimStartHandle.Width);
        var trimEndLeft = PositionForSeconds(viewModel.TrimEndSeconds, duration, width, TrimEndHandle.Width);

        Canvas.SetLeft(WaveformPlayhead, playheadLeft);
        Canvas.SetLeft(TrimStartHandle, trimStartLeft);
        Canvas.SetLeft(TrimEndHandle, trimEndLeft);
    }

    private static double PositionForSeconds(double seconds, double duration, double width, double markerWidth)
    {
        var ratio = duration <= 0 ? 0 : Math.Clamp(seconds / duration, 0, 1);
        return Math.Clamp(ratio * width, 0, Math.Max(0, width - markerWidth));
    }
}
