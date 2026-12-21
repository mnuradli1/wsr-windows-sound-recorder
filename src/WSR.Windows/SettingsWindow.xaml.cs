using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using WSR.Core.Models;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;

namespace WSR.Windows;

public partial class SettingsWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    public SettingsWindow(object dataContext, int initialTabIndex = 0)
    {
        InitializeComponent();
        DataContext = dataContext;
        if (SettingsTabs.Items.Count > 0)
        {
            SettingsTabs.SelectedIndex = Math.Clamp(initialTabIndex, 0, SettingsTabs.Items.Count - 1);
        }

        SourceInitialized += (_, _) => ApplyTitleBarTheme();
        if (dataContext is MainViewModel viewModel)
        {
            viewModel.RefreshCloudflareR2CredentialState();
            viewModel.RefreshWhisperModelState();
            viewModel.Settings.PropertyChanged += OnSettingsPropertyChanged;
            Closed += (_, _) => viewModel.Settings.PropertyChanged -= OnSettingsPropertyChanged;
        }
    }

    private void OnSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SelectedTheme))
        {
            ApplyTitleBarTheme();
        }
    }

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

    private void SettingsProviderKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.Settings.ApiKeyDraft = SettingsProviderKeyBox.Password;
        }
    }

    private void SettingsUseKey_Click(object sender, RoutedEventArgs e)
    {
        Dispatcher.BeginInvoke(() => SettingsProviderKeyBox.Clear(), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void SaveR2Credentials_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        viewModel.SaveCloudflareR2Secrets(
            R2AccessKeyBox.Password,
            R2SecretKeyBox.Password,
            R2PassphraseBox.Password);
        R2AccessKeyBox.Clear();
        R2SecretKeyBox.Clear();
        R2PassphraseBox.Clear();
    }

    private void BrowseObsidianVault_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Select Obsidian Vault Folder"
        };
        if (!string.IsNullOrWhiteSpace(viewModel.Settings.ObsidianVaultPath))
        {
            dialog.InitialDirectory = viewModel.Settings.ObsidianVaultPath;
        }

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            viewModel.Settings.ObsidianVaultPath = dialog.FolderName;
        }
    }

    private void BrowseCalendarIcs_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Calendar File (.ics)",
            Filter = "iCalendar Files (*.ics)|*.ics|All Files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            viewModel.Settings.CalendarIcsSource = dialog.FileName;
            viewModel.SyncCalendarCommand.Execute(null);
        }
    }

    private void SaveWebhookSecret_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        viewModel.SaveSummaryWebhookSecret(WebhookSecretBox.Password);
        WebhookSecretBox.Clear();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
