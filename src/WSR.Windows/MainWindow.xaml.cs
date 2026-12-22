using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Win32;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;

namespace WSR.Windows;

public partial class MainWindow : Window
{
    private MainViewModel? attachedViewModel;
    private bool? lastCompactLayout;
    private Border? draggingTrimHandle;
    private bool shutdownStarted;
    private bool shutdownCompleted;
    private bool powerEventsSubscribed;
    private bool trayHintShown;
    private IInputElement? settingsFocusBeforeOpen;
    private bool restoreSettingsFocusOnClose;
    private bool restoreRenameFocusOnClose;
    private GlobalHotkeyService? globalHotkey;
    private GlobalHotkeyService? globalBookmarkHotkey;
    private GlobalHotkeyService? globalQuickNoteHotkey;
    private FloatingRecordingPillWindow? floatingPill;
    private TrayIconService? trayIcon;
    private HwndSource? windowHwndSource;
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;

    public MainWindow()
        : this(new AppSettingsStore())
    {
    }

    internal MainWindow(IAppSettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        InitializeComponent();
        Language = XmlLanguage.GetLanguage(LocalizationService.Current.Culture.IetfLanguageTag);
        var secretProvider = new InMemorySecretProvider();
        MainViewModel? mainViewModel = null;
        var aiHttpClient = new HttpClient(new LocalOnlyHttpMessageHandler(() => mainViewModel?.Settings.LocalOnlyMode == true))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        var aiService = new ProviderAIService(
            httpClient: aiHttpClient,
            secretProvider: secretProvider,
            selectedWhisperModelProvider: () => mainViewModel?.Settings.LocalWhisperModel ?? "base",
            isLocalOnlyMode: () => mainViewModel?.Settings.LocalOnlyMode == true,
            customVocabularyProvider: () => mainViewModel?.Settings.CustomVocabulary);
        mainViewModel = new MainViewModel(
            new WindowsAudioRecorder(),
            aiService,
            new WindowsAudioDeviceCatalog(),
            settingsStore,
            new WindowsCredentialStore(),
            new WindowsAudioDeviceMonitor(),
            secretProvider,
            new WasapiAudioPlaybackEngine());
        DataContext = mainViewModel;
        Loaded += OnLoaded;
        ContentRendered += OnContentRendered;
        SizeChanged += OnWindowSizeChanged;
        Closing += OnClosing;
        StateChanged += OnWindowStateChanged;
        SourceInitialized += (_, _) => ConfigureShellServices();
        try
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
            powerEventsSubscribed = true;
        }
        catch
        {
            // Some locked-down Windows sessions do not expose SystemEvents.
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        // WM_GETMINMAXINFO constrains the maximized bounds to the active monitor's
        // work area at native DPI, so no hardcoded primary-screen margin hack is needed.
        RootLayout.Margin = new Thickness(0);
        if (WindowState == WindowState.Minimized &&
            DataContext is MainViewModel { Settings.MinimizeToTray: true } &&
            trayIcon is not null)
        {
            Hide();
            if (!trayHintShown)
            {
                trayHintShown = true;
                trayIcon.ShowBalloon(
                    LocalizationService.Current.Get("TrayStillRunningTitle"),
                    LocalizationService.Current.Get("TrayStillRunningMessage"));
            }
        }
        else if (WindowState != WindowState.Minimized)
        {
            ForceWindowRepaint();
        }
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

    private void OpenFullSettings_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsPopup.IsOpen)
        {
            SettingsToggle.IsChecked = false;
        }

        var dialog = new SettingsWindow(DataContext, initialTabIndex: 0)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OpenAdvancedSettings_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsPopup.IsOpen)
        {
            SettingsToggle.IsChecked = false;
        }

        var dialog = new SettingsWindow(DataContext, initialTabIndex: 2)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OpenActionItems_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var dialog = new ActionItemsWindow(
            viewModel,
            recordingId =>
            {
                var target = viewModel.Library.Recordings.FirstOrDefault(r => r.Id == recordingId)
                    ?? viewModel.Library.AllRecordings.FirstOrDefault(r => r.Id == recordingId);
                if (target is not null)
                {
                    viewModel.SelectedRecording = target;
                    WorkspaceTabs.SelectedIndex = 1;
                }
            })
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        AttachViewModel(viewModel);
        LanguagePreferenceBox.SelectedValue = viewModel.Settings.SelectedLanguage.ToString();

        var workAreaWidth = SystemParameters.WorkArea.Width;
        var workAreaHeight = SystemParameters.WorkArea.Height;
        if (viewModel.Settings.WindowWidth >= MinWidth)
        {
            Width = Math.Min(viewModel.Settings.WindowWidth, Math.Max(MinWidth, workAreaWidth));
        }

        if (viewModel.Settings.WindowHeight >= MinHeight)
        {
            Height = Math.Min(viewModel.Settings.WindowHeight, Math.Max(MinHeight, workAreaHeight));
        }

        ApplyResponsiveLayout();

        await viewModel.InitializeAsync();
    }

    private async void OnContentRendered(object? sender, EventArgs e)
    {
        // Loaded is raised while WPF is still inside Window.Show(). Opening a
        // modal dialog there can stop Show() before the owner gets a visible
        // native window, which makes startup look hung. ContentRendered runs
        // after the main window is visible and gives the recovery prompt a
        // reliable owner in the foreground.
        ContentRendered -= OnContentRendered;

        if (DataContext is MainViewModel vm &&
            vm.Settings.EnableAutoCheckUpdates &&
            !vm.Settings.LocalOnlyMode)
        {
            _ = Dispatcher.BeginInvoke(() => vm.CheckForAppUpdatesCommand.Execute(null), DispatcherPriority.Background);
        }

        if (DataContext is not MainViewModel { PendingRecoveryCount: > 0 } viewModel)
        {
            return;
        }

        Activate();
        var answer = System.Windows.MessageBox.Show(
            this,
            LocalizationService.Current.Format("RecoveryPrompt", viewModel.PendingRecoveryCount),
            LocalizationService.Current.Get("RecoverRecordings"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes)
        {
            await viewModel.RecoverInterruptedRecordingsAsync();
        }
    }

    private void MainWindow_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) &&
                    e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files &&
                    files.Any(IsSupportedAudioFile)
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private async void MainWindow_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (DataContext is MainViewModel viewModel &&
            e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files)
        {
            await viewModel.ImportAudioFilesAsync(files.Where(IsSupportedAudioFile));
        }

        e.Handled = true;
    }

    private static bool IsSupportedAudioFile(string path)
    {
        var extension = System.IO.Path.GetExtension(path);
        return extension.Equals(".wav", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase);
    }

    private void MainWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.F11 && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (DataContext is MainViewModel zenVm)
            {
                zenVm.ToggleZenFocusModeCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OpenCommandPalette();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (SettingsPopup.IsOpen)
            {
                SettingsToggle.IsChecked = false;
            }

            LibrarySearchBox.Focus();
            LibrarySearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers != ModifierKeys.None ||
            IsTextInputElement(Keyboard.FocusedElement) ||
            DataContext is not MainViewModel viewModel ||
            viewModel.IsRecording ||
            !viewModel.Playback.CanPlaySelected)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Space when Keyboard.FocusedElement is not System.Windows.Controls.Primitives.ButtonBase:
            case Key.K:
                viewModel.Playback.TogglePlaybackCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.J:
                viewModel.SeekRelative(-10);
                e.Handled = true;
                break;
            case Key.L:
                viewModel.SeekRelative(10);
                e.Handled = true;
                break;
            case Key.Left when Keyboard.FocusedElement is not Slider:
                viewModel.SeekRelative(-5);
                e.Handled = true;
                break;
            case Key.Right when Keyboard.FocusedElement is not Slider:
                viewModel.SeekRelative(5);
                e.Handled = true;
                break;
        }
    }

    private static bool IsTextInputElement(IInputElement? element) =>
        element is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox or System.Windows.Controls.ComboBox;

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (shutdownCompleted)
        {
            return;
        }

        e.Cancel = true;
        if (shutdownStarted)
        {
            return;
        }

        shutdownStarted = true;
        try
        {
            if (DataContext is MainViewModel viewModel)
            {
                viewModel.SaveWindowBounds(Width, Height);
                await viewModel.ShutdownAsync();
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                this,
                LocalizationService.Current.Format("ShutdownFailureMessage", ex.Message),
                LocalizationService.Current.Get("ShutdownTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            (DataContext as IDisposable)?.Dispose();
        }
        finally
        {
            if (powerEventsSubscribed)
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                SystemEvents.SessionSwitch -= OnSessionSwitch;
                powerEventsSubscribed = false;
            }

            DisposeGlobalHotkey();
            CloseFloatingPill();
            DisposeTrayIcon();
            if (windowHwndSource is not null)
            {
                windowHwndSource.RemoveHook(WindowProc);
                windowHwndSource = null;
            }

            AttachViewModel(null);
            shutdownCompleted = true;
            shutdownStarted = false;
            _ = Dispatcher.BeginInvoke(Close);
        }
    }

    private void ConfigureShellServices()
    {
        if (windowHwndSource is null)
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                windowHwndSource = HwndSource.FromHwnd(handle);
                windowHwndSource?.AddHook(WindowProc);
                ApplyMainWindowDwmStyle(handle);
            }
        }

        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        if (viewModel.Settings.MinimizeToTray)
        {
            if (trayIcon is null)
            {
                trayIcon = new TrayIconService();
                trayIcon.ShowRequested += RestoreFromTray;
                trayIcon.ToggleRecordingRequested += OnShellToggleRecordingRequested;
                trayIcon.ExitRequested += Close;
            }

            trayIcon.UpdateRecordingState(viewModel.IsRecording);
        }
        else
        {
            DisposeTrayIcon();
        }

        if (!viewModel.Settings.EnableGlobalHotkey)
        {
            DisposeGlobalHotkey();
            return;
        }

        if (globalHotkey is not null)
        {
            return;
        }

        var hotkey = new GlobalHotkeyService();
        hotkey.Pressed += OnShellToggleRecordingRequested;
        if (!hotkey.Register(this, ModifierKeys.Control | ModifierKeys.Alt, Key.R))
        {
            hotkey.Pressed -= OnShellToggleRecordingRequested;
            hotkey.Dispose();
            var title = LocalizationService.Current.Get("GlobalShortcutUnavailableTitle");
            var message = LocalizationService.Current.Get("GlobalShortcutUnavailableMessage");
            if (trayIcon is not null)
            {
                trayIcon.ShowBalloon(title, message);
            }
            else
            {
                System.Windows.MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
            }

            return;
        }

        globalHotkey = hotkey;

        if (globalBookmarkHotkey is null)
        {
            var bookmarkHotkey = new GlobalHotkeyService(0x5754);
            bookmarkHotkey.Pressed += OnShellBookmarkRequested;
            if (bookmarkHotkey.Register(this, ModifierKeys.Control | ModifierKeys.Shift, Key.M))
            {
                globalBookmarkHotkey = bookmarkHotkey;
            }
            else
            {
                bookmarkHotkey.Pressed -= OnShellBookmarkRequested;
                bookmarkHotkey.Dispose();
            }
        }

        if (globalQuickNoteHotkey is null)
        {
            var quickNoteHotkey = new GlobalHotkeyService(0x5755);
            quickNoteHotkey.Pressed += OnShellQuickNoteRequested;
            if (quickNoteHotkey.Register(this, ModifierKeys.Control | ModifierKeys.Shift, Key.N))
            {
                globalQuickNoteHotkey = quickNoteHotkey;
            }
            else
            {
                quickNoteHotkey.Pressed -= OnShellQuickNoteRequested;
                quickNoteHotkey.Dispose();
            }
        }
    }

    private void OnShellQuickNoteRequested()
    {
        Dispatcher.BeginInvoke(OpenQuickNoteDialog);
    }

    private void OnShellBookmarkRequested()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (DataContext is not MainViewModel viewModel)
            {
                return;
            }

            viewModel.AddLiveBookmarkCommand.Execute(null);
            if (!IsVisible && trayIcon is not null)
            {
                trayIcon.ShowBalloon("WSR Bookmark", viewModel.StatusMessage);
            }
        });
    }

    private void DisposeGlobalHotkey()
    {
        if (globalHotkey is not null)
        {
            globalHotkey.Pressed -= OnShellToggleRecordingRequested;
            globalHotkey.Dispose();
            globalHotkey = null;
        }

        if (globalBookmarkHotkey is not null)
        {
            globalBookmarkHotkey.Pressed -= OnShellBookmarkRequested;
            globalBookmarkHotkey.Dispose();
            globalBookmarkHotkey = null;
        }

        if (globalQuickNoteHotkey is not null)
        {
            globalQuickNoteHotkey.Pressed -= OnShellQuickNoteRequested;
            globalQuickNoteHotkey.Dispose();
            globalQuickNoteHotkey = null;
        }
    }

    private void UpdateFloatingRecordingPill(MainViewModel viewModel)
    {
        if (viewModel.IsRecording && viewModel.Settings.EnableFloatingRecordingPill)
        {
            if (floatingPill is null)
            {
                floatingPill = new FloatingRecordingPillWindow(viewModel);
                floatingPill.Closed += (_, _) => floatingPill = null;
                floatingPill.Show();
            }
        }
        else
        {
            CloseFloatingPill();
        }
    }

    private void CloseFloatingPill()
    {
        if (floatingPill is null)
        {
            return;
        }

        var pill = floatingPill;
        floatingPill = null;
        try
        {
            pill.Close();
        }
        catch
        {
        }

        ForceWindowRepaint();
    }

    private void DisposeTrayIcon()
    {
        if (trayIcon is null)
        {
            return;
        }

        trayIcon.ShowRequested -= RestoreFromTray;
        trayIcon.ToggleRecordingRequested -= OnShellToggleRecordingRequested;
        trayIcon.ExitRequested -= Close;
        trayIcon.Dispose();
        trayIcon = null;
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
        ForceWindowRepaint();
    }

    private async void OnShellToggleRecordingRequested()
    {
        if (DataContext is MainViewModel viewModel)
        {
            var wasRecording = viewModel.IsRecording;
            await viewModel.ToggleRecordingFromShellAsync();
            if (wasRecording != viewModel.IsRecording && trayIcon is not null)
            {
                trayIcon.ShowBalloon(
                    LocalizationService.Current.Get(viewModel.IsRecording ? "TrayRecordingTitle" : "AppTitle"),
                    LocalizationService.Current.Get(
                        viewModel.IsRecording ? "TrayRecordingStartedMessage" : "TrayRecordingStoppedMessage"));
            }
        }
    }

    private async void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode is not (PowerModes.Suspend or PowerModes.Resume) || DataContext is not MainViewModel viewModel)
        {
            return;
        }

        try
        {
            var task = await Dispatcher.InvokeAsync(() =>
                e.Mode == PowerModes.Suspend
                    ? viewModel.HandleSystemSuspendAsync()
                    : viewModel.HandleSystemResumeAsync());
            await task;
            if (e.Mode == PowerModes.Resume)
            {
                ForceWindowRepaint();
            }
        }
        catch
        {
            // The view model surfaces actionable capture failures itself.
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        ForceWindowRepaint();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
        {
            ForceWindowRepaint();
        }
    }

    private void ForceWindowRepaint()
    {
        if (shutdownCompleted)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (shutdownCompleted || !IsVisible)
            {
                return;
            }

            InvalidateVisual();
            RootLayout?.InvalidateVisual();
            UpdateLayout();

            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                _ = RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwErase | RdwFrame | RdwAllChildren | RdwUpdateNow);
            }
        }, DispatcherPriority.Render);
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
            attachedViewModel.Settings.PropertyChanged -= OnSettingsPropertyChanged;
            attachedViewModel.RenameRequested -= OnViewModelRenameRequested;
            attachedViewModel.ManageTagsRequested -= OnViewModelManageTagsRequested;
            attachedViewModel.OpenNotesTabRequested -= OnViewModelOpenNotesTabRequested;
            attachedViewModel.MoveFolderRequested -= OnViewModelMoveFolderRequested;
        }

        attachedViewModel = viewModel;
        if (attachedViewModel is not null)
        {
            attachedViewModel.PropertyChanged += OnViewModelPropertyChanged;
            attachedViewModel.Settings.PropertyChanged += OnSettingsPropertyChanged;
            attachedViewModel.RenameRequested += OnViewModelRenameRequested;
            attachedViewModel.ManageTagsRequested += OnViewModelManageTagsRequested;
            attachedViewModel.OpenNotesTabRequested += OnViewModelOpenNotesTabRequested;
            attachedViewModel.MoveFolderRequested += OnViewModelMoveFolderRequested;
            Dispatcher.BeginInvoke(() =>
            {
                UpdateWaveformMarkers();
                ApplyZenFocusLayout(attachedViewModel.IsZenFocusMode);
                ApplyNoteSplitLayout(attachedViewModel.IsNoteSplitViewEnabled);
                SummaryMarkdownViewer.Document = MarkdownFlowDocumentBuilder.Build(attachedViewModel.SummaryText);
            }, DispatcherPriority.Background);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.StatusMessage))
        {
            RaiseLiveRegionChanged(StatusLiveText);
        }

        if (e.PropertyName == nameof(MainViewModel.ErrorBannerText))
        {
            RaiseLiveRegionChanged(ErrorLiveText);
        }

        if (e.PropertyName == nameof(MainViewModel.IsRecording) && sender is MainViewModel stateViewModel)
        {
            trayIcon?.UpdateRecordingState(stateViewModel.IsRecording);
            Dispatcher.BeginInvoke(() => UpdateFloatingRecordingPill(stateViewModel), DispatcherPriority.Normal);
        }

        if (e.PropertyName == nameof(MainViewModel.IsZenFocusMode) && sender is MainViewModel zenVm)
        {
            Dispatcher.BeginInvoke(() => ApplyZenFocusLayout(zenVm.IsZenFocusMode), DispatcherPriority.Normal);
        }

        if (e.PropertyName == nameof(MainViewModel.IsNoteSplitViewEnabled) && sender is MainViewModel splitVm)
        {
            Dispatcher.BeginInvoke(() => ApplyNoteSplitLayout(splitVm.IsNoteSplitViewEnabled), DispatcherPriority.Normal);
        }

        if (e.PropertyName == nameof(MainViewModel.SummaryText) && sender is MainViewModel summaryVm)
        {
            Dispatcher.BeginInvoke(() =>
            {
                SummaryMarkdownViewer.Document = MarkdownFlowDocumentBuilder.Build(summaryVm.SummaryText);
            }, DispatcherPriority.Background);
        }

        if (e.PropertyName is nameof(MainViewModel.PlaybackPositionSeconds)
            or nameof(MainViewModel.SelectedRecording)
            or nameof(MainViewModel.TrimStartSeconds)
            or nameof(MainViewModel.TrimEndSeconds)
            or nameof(MainViewModel.SelectedRecordingDurationSeconds)
            or nameof(MainViewModel.HasActiveTrim)
            or nameof(MainViewModel.SelectedRecordingBookmarks)
            or nameof(MainViewModel.SelectedRecordingChapters))
        {
            Dispatcher.BeginInvoke(UpdateWaveformMarkers, DispatcherPriority.Background);
        }
    }

    private void RaiseLiveRegionChanged(UIElement element)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var peer = UIElementAutomationPeer.FromElement(element) ??
                       UIElementAutomationPeer.CreatePeerForElement(element);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }, DispatcherPriority.Loaded);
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

    private void LibrarySearchBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Down || LibraryList.Items.Count == 0)
        {
            return;
        }

        var item = LibraryList.SelectedItem ?? LibraryList.Items[0];
        LibraryList.SelectedItem = item;
        LibraryList.ScrollIntoView(item);
        Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(LibraryList.SelectedItem, item))
            {
                return;
            }

            if (LibraryList.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem container)
            {
                container.Focus();
            }
            else
            {
                LibraryList.Focus();
            }
        }, DispatcherPriority.Loaded);
        e.Handled = true;
    }

    private void LibraryList_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.F2)
        {
            return;
        }

        OpenRenamePopup();
        e.Handled = RenamePopup.IsOpen;
    }

    private void TranscriptSegmentsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is DataGrid { SelectedItem: { } selected } grid)
        {
            grid.ScrollIntoView(selected);
        }
    }

    private void LibraryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not System.Windows.Controls.ListBox listBox || listBox.SelectedItem is not { } item)
        {
            return;
        }

        // Programmatic selections (refresh, import, rename) should be visible,
        // but scrolling must never take keyboard focus away from the current control.
        Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(listBox.SelectedItem, item))
            {
                listBox.ScrollIntoView(item);
            }
        }, DispatcherPriority.Loaded);
    }

    private void ProviderKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox passwordBox && DataContext is MainViewModel viewModel)
        {
            viewModel.Settings.ApiKeyDraft = passwordBox.Password;
        }
    }

    private void OnSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.EnableGlobalHotkey) or nameof(SettingsViewModel.MinimizeToTray))
        {
            ConfigureShellServices();
        }

        if (e.PropertyName == nameof(SettingsViewModel.SelectedTheme))
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                ApplyMainWindowDwmStyle(hwnd);
            }

            if (DataContext is MainViewModel themeVm)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    SummaryMarkdownViewer.Document = MarkdownFlowDocumentBuilder.Build(themeVm.SummaryText);
                }, DispatcherPriority.Background);
            }
        }

        if (e.PropertyName == nameof(SettingsViewModel.SelectedLanguage) &&
            DataContext is MainViewModel viewModel)
        {
            LanguagePreferenceBox.SelectedValue = viewModel.Settings.SelectedLanguage.ToString();
            Language = XmlLanguage.GetLanguage(LocalizationService.Current.Culture.IetfLanguageTag);
        }
    }

    private void LanguagePreferenceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel ||
            LanguagePreferenceBox.SelectedValue is not string selected ||
            !Enum.TryParse<AppLanguagePreference>(selected, out var preference) ||
            viewModel.Settings.SelectedLanguage == preference)
        {
            return;
        }

        viewModel.Settings.SelectedLanguage = preference;
        Language = XmlLanguage.GetLanguage(LocalizationService.Current.Culture.IetfLanguageTag);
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

    private void OnViewModelRenameRequested(object? sender, EventArgs e)
    {
        // Let any open ContextMenu close cleanly before opening RenamePopup (StaysOpen=False).
        Dispatcher.BeginInvoke(OpenRenamePopup, DispatcherPriority.Input);
    }

    private void RenameSelected_Click(object sender, RoutedEventArgs e)
    {
        OpenRenamePopup();
    }

    private void RenameSpeaker_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel || !viewModel.CanBulkRenameSpeakers)
        {
            return;
        }

        var speakers = viewModel.GetSelectedRecordingSpeakers();
        if (speakers.Count == 0)
        {
            viewModel.StatusMessage = "No speaker labels found in this transcript yet.";
            return;
        }

        var dialog = new Window
        {
            Title = "Bulk Rename Speaker",
            Owner = this,
            Width = 420,
            Height = 250,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = (System.Windows.Media.Brush)FindResource("WindowBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
        };
        dialog.SourceInitialized += (_, _) => ApplyDialogDarkTitleBar(dialog);

        var speakerCombo = new System.Windows.Controls.ComboBox
        {
            ItemsSource = speakers,
            SelectedIndex = 0,
            Margin = new Thickness(0, 4, 0, 12)
        };
        var newNameBox = new System.Windows.Controls.TextBox
        {
            Margin = new Thickness(0, 4, 0, 14)
        };
        var okButton = new System.Windows.Controls.Button
        {
            Content = "Rename All",
            Style = (Style)FindResource("PrimaryButton"),
            IsDefault = true,
            Width = 108
        };
        var cancelButton = new System.Windows.Controls.Button
        {
            Content = LocalizationService.Current.Get("Cancel"),
            IsCancel = true,
            Width = 90,
            Margin = new Thickness(0, 0, 8, 0)
        };
        okButton.Click += (_, _) =>
        {
            if (speakerCombo.SelectedItem is string oldSpeaker && !string.IsNullOrWhiteSpace(newNameBox.Text))
            {
                viewModel.BulkRenameSpeaker(oldSpeaker, newNameBox.Text.Trim());
                dialog.DialogResult = true;
            }
        };

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Speaker to rename (updates transcript, segments & summary)", Style = (Style)FindResource("SectionLabel") });
        panel.Children.Add(speakerCombo);
        panel.Children.Add(new TextBlock { Text = "New speaker name", Style = (Style)FindResource("SectionLabel") });
        panel.Children.Add(newNameBox);
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(okButton);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => newNameBox.Focus();
        dialog.ShowDialog();
    }

    private void CommandPaletteButton_Click(object sender, RoutedEventArgs e)
    {
        OpenCommandPalette();
    }

    private void OpenCommandPalette()
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var items = new List<CommandPaletteItem>
        {
            new(
                "New Standalone Note",
                "Create a blank Markdown note (attach audio recording anytime)",
                "Notes",
                "\uE70F",
                () => viewModel.CreateNewNoteCommand.Execute(null),
                "note create markdown standalone"),
            new(
                "Quick Capture Note (Ctrl+Shift+N)",
                "Capture a fast note to today's Daily Note or Inbox from anywhere",
                "Notes",
                "\uE70B",
                OpenQuickNoteDialog,
                "quick note daily capture"),
            new(
                viewModel.IsZenFocusMode ? "Exit Zen Focus Mode (F11)" : "Enter Zen Focus Mode (F11)",
                "Hide library sidebar for distraction-free writing & reviewing",
                "Notes",
                "\uE740",
                () => viewModel.ToggleZenFocusModeCommand.Execute(null),
                "zen focus fullscreen distraction free"),
            new(
                "Open People & Speakers Directory",
                "Browse people across all meetings, open tasks & history",
                "Notes",
                "\uE716",
                () => OpenPeopleDirectory_Click(this, new RoutedEventArgs()),
                "people contacts speakers directory"),
            new(
                "2-Way Sync Obsidian / Markdown Vault",
                "Push WSR notes to vault & pull external edits back into WSR",
                "Notes",
                "\uE895",
                () => viewModel.SyncMarkdownVaultNowCommand.Execute(null),
                "obsidian vault markdown sync"),
            new(
                viewModel.IsSelectedRecordingPinned ? "Unpin Current Note" : "Pin Current Note to Top",
                "Pin or unpin the selected meeting/note at the top of the library",
                "Notes",
                "\uE718",
                () => viewModel.TogglePinSelectedCommand.Execute(null),
                "pin top favorite"),
            new(
                "Move Note to Folder...",
                "Organize the selected note into a folder/notebook",
                "Notes",
                "\uE8B7",
                () => viewModel.RequestMoveFolderCommand.Execute(null),
                "folder notebook move organize"),
            new(
                viewModel.IsRecording ? "Stop Recording" : "Start Recording",
                "Toggle active audio recording (Ctrl+R)",
                "Action",
                "\uE720",
                () => viewModel.ToggleRecordingCommand.Execute(null),
                "record capture mic"),
            new(
                "Toggle Light / Dark Theme",
                "Switch between Alabaster Light and Obsidian Dark",
                "Appearance",
                "\uE793",
                () => viewModel.ToggleQuickThemeCommand.Execute(null),
                "theme dark light mode"),
            new(
                "Open Settings",
                "General, Audio & Self-Test, AI & Privacy, Storage & Cloud, About",
                "Settings",
                "\uE713",
                () =>
                {
                    var dlg = new SettingsWindow(DataContext, 0) { Owner = this };
                    dlg.ShowDialog();
                },
                "preferences config"),
            new(
                "Open Action Items Hub",
                "View and check off tasks across all meetings",
                "AI & Notes",
                "\uE73A",
                () => OpenActionItems_Click(this, new RoutedEventArgs()),
                "tasks todo checklist"),
            new(
                "Ask AI Across Meetings",
                "Query transcripts across selected meetings with timestamp citations",
                "AI & Notes",
                "\uE99A",
                () => AskMeetings_Click(this, new RoutedEventArgs()),
                "chat search ai"),
            new(
                "Smart Auto-Title Selected Recording",
                "Generate a descriptive meeting title from the current transcript",
                "AI & Notes",
                "\uE945",
                () => viewModel.SuggestSmartTitleForSelectedCommand.Execute(null),
                "rename ai title"),
            new(
                "Bulk Rename Speaker",
                "Replace a speaker label across transcript, segments & summary",
                "AI & Notes",
                "\uE77B",
                () => RenameSpeaker_Click(this, new RoutedEventArgs()),
                "speaker find replace"),
            new(
                "Export Highlight Clip (M4A / WAV)",
                "Save the selected waveform range as a shareable clip",
                "Review",
                "\uE8C6",
                () => ExportHighlightClip_Click(this, new RoutedEventArgs()),
                "trim clip audio"),
            new(
                "Copy Recap for WhatsApp / Slack",
                "Format the current meeting summary cleanly for chat paste",
                "Follow-Up",
                "\uE8C8",
                () => viewModel.CopySummaryForChatCommand.Execute(null),
                "whatsapp slack share copy"),
            new(
                "Create Follow-Up Email Draft",
                "Open default email app pre-filled with meeting recap & action items",
                "Follow-Up",
                "\uE715",
                () => viewModel.OpenFollowUpEmailDraftCommand.Execute(null),
                "email mailto follow up"),
            new(
                "Send Summary to Webhook",
                "POST meeting summary & action items to your configured webhook",
                "Automation",
                "\uE724",
                () => viewModel.SendSummaryWebhookNowCommand.Execute(null),
                "webhook n8n zapier notion slack"),
            new(
                "Sync Calendar Feed (.ics)",
                "Refresh active and upcoming calendar meetings",
                "Calendar",
                "\uE787",
                () => viewModel.SyncCalendarCommand.Execute(null),
                "schedule ics google outlook"),
            new(
                "Run Audio & AAC Self-Test",
                "Verify microphone, WASAPI loopback, AAC codec, and free disk space",
                "Diagnostics",
                "\uE9D9",
                () => viewModel.RunAudioSelfTestCommand.Execute(null),
                "audio health test"),
            new(
                "Check for App Updates",
                "Check GitHub Releases for a newer WSR version",
                "About",
                "\uE895",
                () => viewModel.CheckForAppUpdatesCommand.Execute(null),
                "update release version")
        };

        foreach (var rec in viewModel.Library.AllRecordings)
        {
            var recording = rec;
            items.Add(new CommandPaletteItem(
                recording.DisplayName,
                $"{recording.StartedAt.LocalDateTime:g} · {TimeSpan.FromSeconds(Math.Max(0, recording.DurationSeconds)):hh\\:mm\\:ss}",
                "Meeting",
                "\uE8D6",
                () =>
                {
                    viewModel.SelectedRecording = recording;
                    WorkspaceTabs.SelectedIndex = 0;
                },
                recording.TagsDisplay));
        }

        var palette = new CommandPaletteWindow(items) { Owner = this };
        palette.ShowDialog();
    }

    private void ExportHighlightClip_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel { SelectedRecording: not null } viewModel)
        {
            return;
        }

        var defaultPath = viewModel.Playback.CreateDefaultHighlightClipPath(".m4a");
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Highlight Audio Clip",
            Filter = "M4A Audio Clip (*.m4a)|*.m4a|WAV Audio Clip (*.wav)|*.wav",
            FileName = System.IO.Path.GetFileName(defaultPath),
            InitialDirectory = System.IO.Path.GetDirectoryName(defaultPath),
            AddExtension = true,
            OverwritePrompt = true
        };

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            viewModel.Playback.TryExportHighlightClip(dialog.FileName, out _);
        }
    }

    private void OnViewModelManageTagsRequested(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (DataContext is not MainViewModel { SelectedRecording: { } selected } viewModel)
            {
                return;
            }

            var dialog = new Window
            {
                Title = "Manage Tags",
                Owner = this,
                Width = 420,
                Height = 190,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize,
                Background = (System.Windows.Media.Brush)FindResource("WindowBrush"),
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
            };
            dialog.SourceInitialized += (_, _) => ApplyDialogDarkTitleBar(dialog);
            var tagsBox = new System.Windows.Controls.TextBox
            {
                Text = selected.TagsDisplay,
                Margin = new Thickness(0, 6, 0, 14)
            };
            var saveButton = new System.Windows.Controls.Button
            {
                Content = "Save Tags",
                Style = (Style)FindResource("PrimaryButton"),
                IsDefault = true,
                Width = 104
            };
            var cancelButton = new System.Windows.Controls.Button
            {
                Content = LocalizationService.Current.Get("Cancel"),
                IsCancel = true,
                Width = 90,
                Margin = new Thickness(0, 0, 8, 0)
            };
            saveButton.Click += (_, _) =>
            {
                viewModel.UpdateSelectedRecordingTags(tagsBox.Text);
                dialog.DialogResult = true;
            };
            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(new TextBlock
            {
                Text = "Tags (comma or space separated, e.g. #client #weekly #design)",
                Style = (Style)FindResource("SectionLabel")
            });
            panel.Children.Add(tagsBox);
            var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
            buttons.Children.Add(cancelButton);
            buttons.Children.Add(saveButton);
            panel.Children.Add(buttons);
            dialog.Content = panel;
            dialog.Loaded += (_, _) =>
            {
                tagsBox.Focus();
                tagsBox.SelectAll();
            };
            dialog.ShowDialog();
        }, DispatcherPriority.Input);
    }

    private void OpenQuickNote_Click(object sender, RoutedEventArgs e)
    {
        OpenQuickNoteDialog();
    }

    private void OpenQuickNoteDialog()
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var dlg = new QuickNoteCaptureWindow(viewModel);
        if (IsVisible)
        {
            dlg.Owner = this;
        }

        dlg.ShowDialog();
    }

    private void OpenPeopleDirectory_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var dialog = new PeopleDirectoryWindow(
            viewModel,
            recordingId =>
            {
                var target = viewModel.Library.Recordings.FirstOrDefault(r => r.Id == recordingId)
                    ?? viewModel.Library.AllRecordings.FirstOrDefault(r => r.Id == recordingId);
                if (target is not null)
                {
                    viewModel.SelectedRecording = target;
                    WorkspaceTabs.SelectedIndex = 1;
                }
            })
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OnViewModelOpenNotesTabRequested(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            WorkspaceTabs.SelectedIndex = 1;
            SelectedNotesBox?.Focus();
        }, DispatcherPriority.Input);
    }

    private void OnViewModelMoveFolderRequested(object? sender, RecordingItem recording)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (DataContext is not MainViewModel viewModel)
            {
                return;
            }

            var dialog = new Window
            {
                Title = "Move to Folder",
                Owner = this,
                Width = 400,
                Height = 195,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize,
                Background = (System.Windows.Media.Brush)FindResource("WindowBrush"),
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
            };
            dialog.SourceInitialized += (_, _) => ApplyDialogDarkTitleBar(dialog);

            var folders = viewModel.Library.AvailableFolders
                .Where(f => !string.Equals(f, NoteMarkdownHelper.AllFoldersFilter, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var folderBox = new System.Windows.Controls.ComboBox
            {
                IsEditable = true,
                ItemsSource = folders,
                Text = recording.FolderName ?? "",
                Margin = new Thickness(0, 6, 0, 14)
            };
            var okButton = new System.Windows.Controls.Button
            {
                Content = "Move",
                Style = (Style)FindResource("PrimaryButton"),
                IsDefault = true,
                Width = 96
            };
            var clearButton = new System.Windows.Controls.Button
            {
                Content = "No Folder",
                Style = (Style)FindResource("QuietButton"),
                Width = 96,
                Margin = new Thickness(0, 0, 8, 0)
            };
            var cancelButton = new System.Windows.Controls.Button
            {
                Content = LocalizationService.Current.Get("Cancel"),
                IsCancel = true,
                Width = 86,
                Margin = new Thickness(0, 0, 8, 0)
            };
            okButton.Click += async (_, _) =>
            {
                await viewModel.MoveSelectedToFolderAsync(folderBox.Text);
                dialog.DialogResult = true;
            };
            clearButton.Click += async (_, _) =>
            {
                await viewModel.MoveSelectedToFolderAsync(null);
                dialog.DialogResult = true;
            };

            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(new TextBlock
            {
                Text = $"Folder / Notebook for '{recording.DisplayName}' (pick or type a new name)",
                Style = (Style)FindResource("SectionLabel"),
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(folderBox);
            var buttons = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right
            };
            buttons.Children.Add(cancelButton);
            buttons.Children.Add(clearButton);
            buttons.Children.Add(okButton);
            panel.Children.Add(buttons);
            dialog.Content = panel;
            dialog.Loaded += (_, _) => folderBox.Focus();
            dialog.ShowDialog();
        }, DispatcherPriority.Input);
    }

    private void ApplyZenFocusLayout(bool zenEnabled)
    {
        if (LibrarySidebarBorder is null || LibraryColumn is null)
        {
            return;
        }

        if (zenEnabled)
        {
            LibrarySidebarBorder.Visibility = Visibility.Collapsed;
            LibraryColumn.MinWidth = 0;
            LibraryColumn.Width = new GridLength(0);
        }
        else
        {
            LibrarySidebarBorder.Visibility = Visibility.Visible;
            LibraryColumn.MinWidth = 300;
            LibraryColumn.Width = new GridLength(lastCompactLayout == true ? 320 : 360);
        }
    }

    private void ApplyNoteSplitLayout(bool splitEnabled)
    {
        if (MyNotesCard is null || AiEnhancedNoteCard is null || NoteRightColumn is null || NoteSpacerColumn is null)
        {
            return;
        }

        if (splitEnabled)
        {
            NoteSpacerColumn.Width = new GridLength(14);
            NoteRightColumn.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(AiEnhancedNoteCard, 0);
            Grid.SetColumn(AiEnhancedNoteCard, 2);
            Grid.SetColumnSpan(AiEnhancedNoteCard, 1);
            AiEnhancedNoteCard.Margin = new Thickness(0);
        }
        else
        {
            NoteSpacerColumn.Width = new GridLength(0);
            NoteRightColumn.Width = new GridLength(0);
            Grid.SetRow(AiEnhancedNoteCard, 1);
            Grid.SetColumn(AiEnhancedNoteCard, 0);
            Grid.SetColumnSpan(AiEnhancedNoteCard, 3);
            AiEnhancedNoteCard.Margin = new Thickness(0, 14, 0, 0);
        }
    }

    private void SelectedNotesBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox box || DataContext is not MainViewModel viewModel)
        {
            return;
        }

        if (e.Key is not (Key.Space or Key.Tab) || Keyboard.Modifiers != ModifierKeys.None)
        {
            return;
        }

        double? timestamp = viewModel.IsRecording
            ? (double?)viewModel.Recording.CurrentDuration.TotalSeconds
            : (viewModel.SelectedRecording?.HasLocalAudio == true ? (double?)viewModel.Playback.PlaybackPositionSeconds : null);

        if (NoteMarkdownHelper.TryExpandTrailingSlashCommand(
                box.Text ?? "",
                box.CaretIndex,
                timestamp,
                DateTimeOffset.Now,
                out var updatedText,
                out var updatedCaret))
        {
            viewModel.SelectedRecordingNotes = updatedText;
            box.CaretIndex = Math.Clamp(updatedCaret, 0, updatedText.Length);
            e.Handled = true;
        }
    }

    private void LiveScratchpadBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox box || DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var elapsedSeconds = viewModel.Recording.CurrentDuration.TotalSeconds;
        if (e.Key is (Key.Space or Key.Tab) && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (NoteMarkdownHelper.TryExpandTrailingSlashCommand(
                    box.Text ?? "",
                    box.CaretIndex,
                    elapsedSeconds,
                    DateTimeOffset.Now,
                    out var updatedText,
                    out var updatedCaret))
            {
                viewModel.LiveScratchpadText = updatedText;
                box.CaretIndex = Math.Clamp(updatedCaret, 0, updatedText.Length);
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && viewModel.AutoTimestampNotes)
        {
            var text = box.Text ?? "";
            var caret = Math.Clamp(box.CaretIndex, 0, text.Length);
            var chip = NoteMarkdownHelper.FormatTimestampChip(elapsedSeconds);
            var insertion = $"\n{chip} ";
            var updated = text.Insert(caret, insertion);
            viewModel.LiveScratchpadText = updated;
            box.CaretIndex = caret + insertion.Length;
            e.Handled = true;
        }
    }

    private void InsertSlashSnippet_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string trigger } ||
            DataContext is not MainViewModel viewModel ||
            SelectedNotesBox is null)
        {
            return;
        }

        double? timestamp = viewModel.IsRecording
            ? (double?)viewModel.Recording.CurrentDuration.TotalSeconds
            : (viewModel.SelectedRecording?.HasLocalAudio == true ? (double?)viewModel.Playback.PlaybackPositionSeconds : null);

        string snippet;
        if (trigger == "[[Link]]")
        {
            var suggestion = viewModel.Library.AllRecordings
                .FirstOrDefault(r => r.Id != viewModel.SelectedRecording?.Id)?.DisplayName ?? "Related Note";
            snippet = $"[[{suggestion}]] ";
        }
        else
        {
            var cmd = NoteMarkdownHelper.Commands.FirstOrDefault(c =>
                string.Equals(c.Trigger, trigger, StringComparison.OrdinalIgnoreCase));
            snippet = cmd is not null
                ? cmd.Expand(timestamp, DateTimeOffset.Now)
                : trigger + " ";
        }

        var text = SelectedNotesBox.Text ?? "";
        var caret = Math.Clamp(SelectedNotesBox.CaretIndex, 0, text.Length);
        var needsNewline = caret > 0 && text[caret - 1] != '\n' && snippet.StartsWith("-", StringComparison.Ordinal);
        var toInsert = (needsNewline ? "\n" : "") + snippet;
        var updated = text.Insert(caret, toInsert);
        viewModel.SelectedRecordingNotes = updated;
        SelectedNotesBox.Focus();
        SelectedNotesBox.CaretIndex = caret + toInsert.Length;
    }

    private void AiNoteActionsButton_Click(object sender, RoutedEventArgs e)
    {
        OpenButtonContextMenu(sender);
    }

    private void ShareSummaryButton_Click(object sender, RoutedEventArgs e)
    {
        OpenButtonContextMenu(sender);
    }

    private void OpenNotesTab_Click(object sender, RoutedEventArgs e)
    {
        WorkspaceTabs.SelectedIndex = 1;
        SelectedNotesBox?.Focus();
    }

    private async void AiNoteTransformMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string action } || DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var selectedFragment = SelectedNotesBox is { SelectionLength: > 0 }
            ? SelectedNotesBox.SelectedText
            : null;
        var start = SelectedNotesBox?.SelectionStart ?? 0;
        var length = SelectedNotesBox?.SelectionLength ?? 0;

        var transformed = await viewModel.TransformSelectedNoteAsync(action, selectedFragment);
        if (transformed is not null && selectedFragment is not null && SelectedNotesBox is not null)
        {
            var current = SelectedNotesBox.Text ?? "";
            if (start >= 0 && start + length <= current.Length)
            {
                var updated = current.Remove(start, length).Insert(start, transformed);
                viewModel.SelectedRecordingNotes = updated;
                viewModel.SaveSelectedRecordingNotesCommand.Execute(null);
            }
        }
    }

    private void AskMeetings_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        if (!viewModel.Library.AllRecordings.Any(r => r.HasTranscript))
        {
            System.Windows.MessageBox.Show(
                this,
                "Transcribe at least one recording before asking AI across meetings.",
                "Ask AI",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var dialog = new AskMeetingsWindow(
            viewModel,
            (recordingId, timestampSeconds) =>
            {
                var target = viewModel.Library.Recordings.FirstOrDefault(r => r.Id == recordingId)
                    ?? viewModel.Library.AllRecordings.FirstOrDefault(r => r.Id == recordingId);
                if (target is not null)
                {
                    viewModel.SelectedRecording = target;
                    viewModel.Playback.PlaybackPositionSeconds = Math.Clamp(
                        timestampSeconds,
                        0,
                        viewModel.Playback.SelectedRecordingDurationSeconds);
                    WorkspaceTabs.SelectedIndex = 0;
                }
            })
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OpenRenamePopup()
    {
        if (DataContext is not MainViewModel { SelectedRecording: not null } viewModel || RenamePopup.IsOpen)
        {
            return;
        }

        viewModel.RenameDraft = viewModel.SelectedRecording.DisplayName;
        restoreRenameFocusOnClose = true;
        RenamePopup.IsOpen = true;
    }

    private void RenamePopup_Opened(object sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            RenameTextBox.Focus();
            RenameTextBox.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    private void RenamePopup_Closed(object sender, EventArgs e)
    {
        if (!restoreRenameFocusOnClose)
        {
            return;
        }

        restoreRenameFocusOnClose = false;
        Dispatcher.BeginInvoke(() =>
        {
            if (LibraryList.SelectedItem is { } item &&
                LibraryList.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem container)
            {
                container.Focus();
                return;
            }

            LibraryList.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void RenamePopup_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            RenamePopup.IsOpen = false;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter &&
            DataContext is MainViewModel viewModel &&
            viewModel.ApplyRenameCommand.CanExecute(null))
        {
            viewModel.ApplyRenameCommand.Execute(null);
            RenamePopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void RenameCancelButton_Click(object sender, RoutedEventArgs e)
    {
        RenamePopup.IsOpen = false;
    }

    private void RenameApplyButton_Click(object sender, RoutedEventArgs e)
    {
        RenamePopup.IsOpen = false;
    }

    private void TranscribePrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel || viewModel.Settings.HasApiKeyForSelectedProvider)
        {
            return;
        }

        var dialog = new SettingsWindow(DataContext, initialTabIndex: 2)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OpenStorageSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(DataContext, initialTabIndex: 3)
        {
            Owner = this
        };
        dialog.ShowDialog();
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
        settingsFocusBeforeOpen = Keyboard.FocusedElement;
        Dispatcher.BeginInvoke(() =>
        {
            ApplyResponsiveLayout();
            if (!ProviderKeyBox.IsKeyboardFocusWithin)
            {
                ThemePreferenceBox.Focus();
            }
        }, DispatcherPriority.Loaded);
    }

    private void SettingsFlyoutPanel_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        restoreSettingsFocusOnClose = true;
        SettingsToggle.IsChecked = false;
        e.Handled = true;
    }

    private void SettingsPopup_Closed(object sender, EventArgs e)
    {
        var focusTarget = settingsFocusBeforeOpen;
        settingsFocusBeforeOpen = null;
        if (!restoreSettingsFocusOnClose)
        {
            return;
        }

        restoreSettingsFocusOnClose = false;
        Dispatcher.BeginInvoke(() =>
        {
            if (focusTarget is UIElement { IsVisible: true, IsEnabled: true } element)
            {
                element.Focus();
            }
            else
            {
                SettingsToggle.Focus();
            }
        }, DispatcherPriority.Loaded);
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
            lastCompactLayout = compact;
            if (DataContext is not MainViewModel { IsZenFocusMode: true })
            {
                LibraryColumn.Width = new GridLength(compact ? 320 : 360);
            }
        }

        var settingsFlyoutWidth = compact ? 420 : 520;
        SettingsFlyoutPanel.Width = settingsFlyoutWidth;
        var settingsMaxHeight = compact ? 360 : 520;

        CaptureSourceColumn.Width = new GridLength(compact ? 220 : 240);
        CaptureMetersColumn.Width = new GridLength(1, GridUnitType.Star);
        CaptureTimerColumn.Width = new GridLength(compact ? 140 : 224);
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

            SelectedHeaderActionsColumn.Width = GridLength.Auto;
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
        WaveformPinsCanvas.Children.Clear();
        if (!canShow)
        {
            WaveformPlayedOverlay.Visibility = Visibility.Collapsed;
            TrimLeftShade.Visibility = Visibility.Collapsed;
            TrimRightShade.Visibility = Visibility.Collapsed;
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

        if (playheadLeft > 1)
        {
            WaveformPlayedOverlay.Visibility = Visibility.Visible;
            WaveformPlayedOverlay.Height = height;
            WaveformPlayedOverlay.Width = Math.Min(width, playheadLeft);
            Canvas.SetLeft(WaveformPlayedOverlay, 0);
        }
        else
        {
            WaveformPlayedOverlay.Visibility = Visibility.Collapsed;
        }

        if (viewModel.HasActiveTrim)
        {
            TrimLeftShade.Visibility = Visibility.Visible;
            TrimLeftShade.Height = height;
            TrimLeftShade.Width = Math.Max(0, trimStartLeft);
            Canvas.SetLeft(TrimLeftShade, 0);

            var rightStart = Math.Min(width, trimEndLeft + TrimEndHandle.Width);
            TrimRightShade.Visibility = Visibility.Visible;
            TrimRightShade.Height = height;
            TrimRightShade.Width = Math.Max(0, width - rightStart);
            Canvas.SetLeft(TrimRightShade, rightStart);
        }
        else
        {
            TrimLeftShade.Visibility = Visibility.Collapsed;
            TrimRightShade.Visibility = Visibility.Collapsed;
        }

        var bookmarkBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
        bookmarkBrush.Freeze();
        foreach (var bookmark in viewModel.SelectedRecordingBookmarks)
        {
            var pinX = PositionForSeconds(bookmark.TimestampSeconds, duration, width, 8);
            var pin = new Border
            {
                Width = 8,
                Height = 14,
                CornerRadius = new CornerRadius(4),
                Background = bookmarkBrush,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = $"Bookmark: {bookmark.Label} ({TimeSpan.FromSeconds(bookmark.TimestampSeconds):mm\\:ss})"
            };
            pin.MouseLeftButtonDown += (_, args) =>
            {
                viewModel.JumpToBookmarkCommand.Execute(bookmark);
                args.Handled = true;
            };
            Canvas.SetLeft(pin, pinX);
            Canvas.SetTop(pin, 0);
            WaveformPinsCanvas.Children.Add(pin);
        }

        var chapterBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(59, 130, 246));
        chapterBrush.Freeze();
        foreach (var chapter in viewModel.SelectedRecordingChapters)
        {
            var pinX = PositionForSeconds(chapter.TimestampSeconds, duration, width, 6);
            var marker = new Border
            {
                Width = 4,
                Height = height,
                CornerRadius = new CornerRadius(2),
                Background = chapterBrush,
                Opacity = 0.72,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = $"Chapter: {chapter.Title} ({TimeSpan.FromSeconds(chapter.TimestampSeconds):hh\\:mm\\:ss})"
            };
            marker.MouseLeftButtonDown += (_, args) =>
            {
                viewModel.JumpToChapterCommand.Execute(chapter);
                args.Handled = true;
            };
            Canvas.SetLeft(marker, pinX);
            Canvas.SetTop(marker, 0);
            WaveformPinsCanvas.Children.Add(marker);
        }
    }

    private static double PositionForSeconds(double seconds, double duration, double width, double markerWidth)
    {
        var ratio = duration <= 0 ? 0 : Math.Clamp(seconds / duration, 0, 1);
        return Math.Clamp(ratio * width, 0, Math.Max(0, width - markerWidth));
    }

    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmGetMinMaxInfo)
        {
            ApplyMonitorWorkAreaMinMaxInfo(hwnd, lParam);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private static void ApplyMonitorWorkAreaMinMaxInfo(IntPtr hwnd, IntPtr lParam)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return;
        }

        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
        {
            return;
        }

        var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        var work = monitorInfo.WorkArea;
        var full = monitorInfo.MonitorArea;
        mmi.MaxPosition.X = Math.Abs(work.Left - full.Left);
        mmi.MaxPosition.Y = Math.Abs(work.Top - full.Top);
        mmi.MaxSize.X = Math.Abs(work.Right - work.Left);
        mmi.MaxSize.Y = Math.Abs(work.Bottom - work.Top);
        Marshal.StructureToPtr(mmi, lParam, fDeleteOld: true);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private static void ApplyMainWindowDwmStyle(IntPtr hwnd)
    {
        try
        {
            var useDark = ThemeService.IsDarkTheme ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
            // DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2 (Windows 11 rounded corners)
            var cornerPref = 2;
            _ = DwmSetWindowAttribute(hwnd, 33, ref cornerPref, sizeof(int));
        }
        catch
        {
        }
    }

    private static void ApplyDialogDarkTitleBar(Window dialog)
    {
        try
        {
            var hwnd = new WindowInteropHelper(dialog).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var useDark = ThemeService.IsDarkTheme ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
        }
        catch
        {
        }
    }

    private const uint RdwInvalidate = 0x0001;
    private const uint RdwErase = 0x0004;
    private const uint RdwAllChildren = 0x0080;
    private const uint RdwUpdateNow = 0x0100;
    private const uint RdwFrame = 0x0400;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorArea;
        public NativeRect WorkArea;
        public uint Flags;
    }
}
