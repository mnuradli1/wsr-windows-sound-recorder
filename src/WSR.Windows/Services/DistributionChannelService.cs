using System.IO;

namespace WSR.Windows.Services;

public enum AppDistributionChannel
{
    Development,
    PortableOrWinget,
    ManagedInstaller
}

/// <summary>
/// Distinguishes portable / WinGet installs from Velopack per-user installs so
/// in-app auto-updaters never collide with package-manager updates.
/// </summary>
public static class DistributionChannelService
{
    public static AppDistributionChannel Detect(string? baseDirectory = null)
    {
        var root = Path.GetFullPath(string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : baseDirectory);

        if (File.Exists(Path.Combine(root, ".wsr-portable")))
        {
            return AppDistributionChannel.PortableOrWinget;
        }

        // WinGet portable installs live under %LocalAppData%\Microsoft\WinGet\Packages
        if (root.Contains(@"\WinGet\Packages\", StringComparison.OrdinalIgnoreCase))
        {
            return AppDistributionChannel.PortableOrWinget;
        }

        // Velopack installs place Update.exe in the parent of the current app directory.
        var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(root))?.FullName;
        if (!string.IsNullOrWhiteSpace(parent) && File.Exists(Path.Combine(parent, "Update.exe")))
        {
            return AppDistributionChannel.ManagedInstaller;
        }

        return AppDistributionChannel.Development;
    }

    public static bool CanSelfUpdate(string? baseDirectory = null) =>
        Detect(baseDirectory) == AppDistributionChannel.ManagedInstaller;
}
