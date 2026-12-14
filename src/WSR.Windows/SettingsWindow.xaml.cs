using System.Windows;
using Microsoft.Win32;
using WSR.Windows.ViewModels;

namespace WSR.Windows;

public partial class SettingsWindow : Window
{
    public SettingsWindow(object dataContext)
    {
        InitializeComponent();
        DataContext = dataContext;
        if (dataContext is MainViewModel viewModel)
        {
            viewModel.RefreshCloudflareR2CredentialState();
            viewModel.RefreshWhisperModelState();
        }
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

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
