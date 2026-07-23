using WSR.Core.Models;

namespace WSR.Core.Storage;

public interface IAppSettingsStore
{
    AppSettings Load();
    void Save(AppSettings settings);
}

public sealed class AppSettingsStore : IAppSettingsStore
{
    private const string AppFolderName = "WSR Windows Sound Recorder";

    public AppSettingsStore(string? settingsPath = null)
    {
        SettingsPath = settingsPath ?? DefaultSettingsPath();
    }

    public string SettingsPath { get; }

    public AppSettings Load()
    {
        return StorageFile.TryReadJson<AppSettings>(SettingsPath, out var settings)
            ? settings!
            : new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        StorageFile.WriteJson(SettingsPath, settings);
    }

    public static string DefaultSettingsPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var root = string.IsNullOrWhiteSpace(appData)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wsr")
            : Path.Combine(appData, AppFolderName);
        return Path.Combine(root, "settings.json");
    }
}
