using Microsoft.Win32;

namespace WSR.Windows.Services;

public interface IWindowsStartupService
{
    bool IsEnabled();
    void SetEnabled(bool enabled, bool startMinimized);
}

/// <summary>
/// Manages per-user Windows sign-in auto-start via HKCU\...\Run without requiring
/// administrator elevation. Supports passing --minimized for silent background tray startup.
/// </summary>
public sealed class WindowsStartupService : IWindowsStartupService
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "WSR Windows Sound Recorder";

    private readonly Func<string?> executablePathProvider;

    public WindowsStartupService(Func<string?>? executablePathProvider = null)
    {
        this.executablePathProvider = executablePathProvider ?? (() => Environment.ProcessPath);
    }

    public bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            return key?.GetValue(ValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }

    public void SetEnabled(bool enabled, bool startMinimized)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true);
            if (key is null)
            {
                return;
            }

            if (!enabled)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                return;
            }

            var exePath = executablePathProvider();
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return;
            }

            var command = BuildStartupCommand(exePath, startMinimized);
            key.SetValue(ValueName, command, RegistryValueKind.String);
        }
        catch
        {
            // Registry writes can be restricted by enterprise policy; fail softly.
        }
    }

    public static string BuildStartupCommand(string executablePath, bool startMinimized)
    {
        var quoted = $"\"{executablePath.Trim().Trim('"')}\"";
        return startMinimized ? $"{quoted} --minimized" : quoted;
    }
}
