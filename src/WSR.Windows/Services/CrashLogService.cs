using System.IO;
using System.Text;

namespace WSR.Windows.Services;

internal static class CrashLogService
{
    private const int RetainedLogCount = 10;
    private const long MaxDailyLogBytes = 5L * 1024 * 1024;
    private static readonly object SyncRoot = new();

    public static string LogsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WSR",
        "Logs");

    public static void WriteInfo(string context, string message) =>
        WriteStructured("INFO", context, message);

    public static void WriteWarning(string context, string message) =>
        WriteStructured("WARN", context, message);

    public static void WriteError(Exception exception, string context)
    {
        ArgumentNullException.ThrowIfNull(exception);
        WriteStructured("ERROR", context, $"{exception.GetType().Name}: {exception.Message}");
    }

    public static void Write(Exception exception, string context)
    {
        ArgumentNullException.ThrowIfNull(exception);
        WriteError(exception, context);

        try
        {
            lock (SyncRoot)
            {
                var directory = LogsDirectory;
                Directory.CreateDirectory(directory);

                var timestamp = DateTimeOffset.Now;
                var path = Path.Combine(directory, $"crash-{timestamp:yyyyMMdd-HHmmss-fff}.log");
                var report = new StringBuilder()
                    .AppendLine($"Timestamp: {timestamp:O}")
                    .AppendLine($"Context: {context}")
                    .AppendLine($"Process: {Environment.ProcessId}")
                    .AppendLine($"Version: {typeof(CrashLogService).Assembly.GetName().Version}")
                    .AppendLine($"Exception: {exception.GetType().FullName}")
                    .AppendLine($"Message: {exception.Message}")
                    .AppendLine("Stack trace:")
                    .AppendLine(exception.StackTrace ?? "(not available)")
                    .ToString();
                File.WriteAllText(path, report, Encoding.UTF8);

                PruneLogsLocked(directory, "crash-*.log");
            }
        }
        catch
        {
            // Best effort only; never throw while processing another exception.
        }
    }

    private static void WriteStructured(string level, string context, string message)
    {
        try
        {
            lock (SyncRoot)
            {
                var directory = LogsDirectory;
                Directory.CreateDirectory(directory);

                var timestamp = DateTimeOffset.Now;
                var path = Path.Combine(directory, $"wsr-{timestamp:yyyyMMdd}.log");
                if (File.Exists(path) && new FileInfo(path).Length >= MaxDailyLogBytes)
                {
                    var rotated = Path.Combine(directory, $"wsr-{timestamp:yyyyMMdd-HHmmss}.log");
                    try
                    {
                        File.Move(path, rotated, overwrite: true);
                    }
                    catch
                    {
                    }
                }

                var sanitized = string.Join(
                    " ",
                    (message ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                var line = $"[{timestamp:O}] [{level}] [PID:{Environment.ProcessId}] [{context}] {sanitized}{Environment.NewLine}";
                File.AppendAllText(path, line, Encoding.UTF8);

                PruneLogsLocked(directory, "wsr-*.log");
            }
        }
        catch
        {
            // Logging must never become another application failure.
        }
    }

    private static void PruneLogsLocked(string directory, string pattern)
    {
        foreach (var stalePath in Directory
                     .EnumerateFiles(directory, pattern)
                     .OrderByDescending(File.GetLastWriteTimeUtc)
                     .Skip(RetainedLogCount))
        {
            try
            {
                File.Delete(stalePath);
            }
            catch
            {
                // Logging must never become another application failure.
            }
        }
    }
}
