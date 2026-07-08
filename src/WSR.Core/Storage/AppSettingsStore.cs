using System.Text.Json;
using WSR.Core.Models;

namespace WSR.Core.Storage;

public sealed class AppSettingsStore
{
    private const string AppFolderName = "WSR Windows Sound Recorder";

    public AppSettingsStore(string? settingsPath = null)
    {
        SettingsPath = settingsPath ?? DefaultSettingsPath();
    }

    public string SettingsPath { get; }

    public AppSettings Load()
    {
        if (!File.Exists(SettingsPath))
        {
            return new AppSettings();
        }

        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonDefaults.Options) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath) ?? ".");
        var json = JsonSerializer.Serialize(settings, JsonDefaults.Options);
        File.WriteAllText(SettingsPath, json);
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
