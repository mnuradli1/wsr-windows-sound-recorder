using System.Diagnostics;
using System.IO;
using System.Windows;

namespace WSR.Windows.Services;

/// <summary>
/// Presentation seam abstracting modal dialogs, clipboard, and shell Explorer
/// actions out of ViewModels so presentation logic stays unit-testable.
/// </summary>
public interface IUserDialogService
{
    string[]? PickAudioFiles(string title);
    string? PickFolder(string title, string? initialDirectory);
    bool Confirm(string message, string title);
    void CopyText(string text);
    void OpenFolder(string folderPath);
    void RevealFileInExplorer(string filePath);
}

public sealed class WindowsUserDialogService : IUserDialogService
{
    public string[]? PickAudioFiles(string title)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = title,
            Filter = "Audio files (*.wav;*.mp3;*.m4a)|*.wav;*.mp3;*.m4a|All files (*.*)|*.*",
            Multiselect = true
        };
        return dialog.ShowDialog() == true ? dialog.FileNames : null;
    }

    public string? PickFolder(string title, string? initialDirectory)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = title,
            InitialDirectory = !string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory)
                ? initialDirectory
                : null
        };
        return dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName)
            ? dialog.FolderName
            : null;
    }

    public bool Confirm(string message, string title) =>
        System.Windows.MessageBox.Show(
            message,
            title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) == MessageBoxResult.Yes;

    public void CopyText(string text) => System.Windows.Clipboard.SetText(text);

    public void OpenFolder(string folderPath)
    {
        Directory.CreateDirectory(folderPath);
        Process.Start(new ProcessStartInfo("explorer.exe", folderPath) { UseShellExecute = true });
    }

    public void RevealFileInExplorer(string filePath)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
    }
}
