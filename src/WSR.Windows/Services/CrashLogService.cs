using System.IO;
using System.Text;

namespace WSR.Windows.Services;

internal static class CrashLogService
{
    private const int RetainedLogCount = 10;
    private static readonly object SyncRoot = new();

    public static void Write(Exception exception, string context)
    {
        ArgumentNullException.ThrowIfNull(exception);

        try
        {
            lock (SyncRoot)
            {
                var directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WSR",
                    "Logs");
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

                foreach (var stalePath in Directory
                             .EnumerateFiles(directory, "crash-*.log")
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
        catch
        {
            // Best effort only; never throw while processing another exception.
        }
    }
}
