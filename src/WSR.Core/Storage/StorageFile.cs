using System.Text;
using System.Text.Json;

namespace WSR.Core.Storage;

/// <summary>
/// Provides durable, same-directory file replacement and best-effort recovery for
/// the small persistence files owned by WSR.
/// </summary>
internal static class StorageFile
{
    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string BackupPathFor(string path) => $"{Path.GetFullPath(path)}.bak";

    public static void WriteJson<T>(string path, T value)
    {
        WriteAllText(path, JsonSerializer.Serialize(value, JsonDefaults.Options));
    }

    public static void WriteAllText(string path, string value, Encoding? encoding = null)
    {
        Write(path, stream =>
        {
            using var writer = new StreamWriter(
                stream,
                encoding ?? Utf8WithoutBom,
                bufferSize: 4096,
                leaveOpen: true);
            writer.Write(value);
            writer.Flush();
        });
    }

    public static void Write(string path, Action<Stream> write)
    {
        WriteCore(path, write, allowOverwrite: true);
    }

    public static void WriteNew(string path, Action<Stream> write)
    {
        WriteCore(path, write, allowOverwrite: false);
    }

    private static void WriteCore(string path, Action<Stream> write, bool allowOverwrite)
    {
        ArgumentNullException.ThrowIfNull(write);

        var destinationPath = Path.GetFullPath(path);
        var directoryPath = Path.GetDirectoryName(destinationPath) ?? ".";
        Directory.CreateDirectory(directoryPath);

        var temporaryPath = Path.Combine(
            directoryPath,
            $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }

            Commit(temporaryPath, destinationPath, keepBackup: true, allowOverwrite);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    public static bool TryReadJson<T>(
        string path,
        out T? value,
        Func<T, bool>? isValid = null)
        where T : class
    {
        var primaryPath = Path.GetFullPath(path);
        var primaryResult = TryDeserialize(primaryPath, isValid, out value);
        if (primaryResult == ReadResult.Success)
        {
            return true;
        }

        if (primaryResult == ReadResult.Unavailable)
        {
            return false;
        }

        if (primaryResult == ReadResult.Invalid)
        {
            Quarantine(primaryPath);
        }

        var backupPath = BackupPathFor(primaryPath);
        var backupResult = TryDeserialize(backupPath, isValid, out value);
        if (backupResult != ReadResult.Success)
        {
            if (backupResult == ReadResult.Invalid)
            {
                Quarantine(backupPath);
            }

            value = null;
            return false;
        }

        // The backup remains available even if restoring the primary fails (for
        // example because another process currently holds the destination open).
        try
        {
            Restore(primaryPath, backupPath);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return true;
    }

    public static void Delete(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
        }

        var backupPath = BackupPathFor(fullPath);
        if (File.Exists(backupPath))
        {
            File.Delete(backupPath);
        }
    }

    public static void Quarantine(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            return;
        }

        try
        {
            var parentPath = Path.GetDirectoryName(fullPath) ?? ".";
            var quarantinePath = Path.Combine(parentPath, ".corrupt");
            Directory.CreateDirectory(quarantinePath);
            var quarantinedName = $"{Path.GetFileName(fullPath)}.{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffffffZ}.{Guid.NewGuid():N}.corrupt";
            File.Move(fullPath, Path.Combine(quarantinePath, quarantinedName));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static ReadResult TryDeserialize<T>(string path, Func<T, bool>? isValid, out T? value)
        where T : class
    {
        value = null;
        if (!File.Exists(path))
        {
            return ReadResult.Missing;
        }

        try
        {
            var json = File.ReadAllText(path);
            value = JsonSerializer.Deserialize<T>(json, JsonDefaults.Options);
            return value is not null && (isValid is null || isValid(value))
                ? ReadResult.Success
                : ReadResult.Invalid;
        }
        catch (JsonException)
        {
            value = null;
            return ReadResult.Invalid;
        }
        catch (IOException)
        {
            value = null;
            return ReadResult.Unavailable;
        }
        catch (UnauthorizedAccessException)
        {
            value = null;
            return ReadResult.Unavailable;
        }
        catch (NotSupportedException)
        {
            value = null;
            return ReadResult.Invalid;
        }
    }

    private static void Restore(string destinationPath, string backupPath)
    {
        var bytes = File.ReadAllBytes(backupPath);
        var directoryPath = Path.GetDirectoryName(destinationPath) ?? ".";
        Directory.CreateDirectory(directoryPath);
        var temporaryPath = Path.Combine(
            directoryPath,
            $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            Commit(temporaryPath, destinationPath, keepBackup: false, allowOverwrite: true);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private static void Commit(
        string temporaryPath,
        string destinationPath,
        bool keepBackup,
        bool allowOverwrite)
    {
        if (!File.Exists(destinationPath))
        {
            File.Move(temporaryPath, destinationPath);
            return;
        }

        if (!allowOverwrite)
        {
            throw new IOException($"A file named '{Path.GetFileName(destinationPath)}' already exists.");
        }

        if (!keepBackup)
        {
            File.Move(temporaryPath, destinationPath, overwrite: true);
            return;
        }

        try
        {
            File.Replace(
                temporaryPath,
                destinationPath,
                BackupPathFor(destinationPath),
                ignoreMetadataErrors: true);
        }
        catch (PlatformNotSupportedException)
        {
            File.Move(temporaryPath, destinationPath, overwrite: true);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private enum ReadResult
    {
        Missing,
        Success,
        Invalid,
        Unavailable
    }
}

internal static class StoragePath
{
    public static string NormalizeRoot(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
    }

    public static bool IsSimpleName(string value)
    {
        return !string.IsNullOrWhiteSpace(value) &&
               !Path.IsPathRooted(value) &&
               string.Equals(Path.GetFileName(value), value, StringComparison.Ordinal) &&
               value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    public static string CombineContained(string rootPath, string fileName)
    {
        if (!IsSimpleName(fileName))
        {
            throw new InvalidDataException("A recording contains an invalid file name.");
        }

        var normalizedRoot = NormalizeRoot(rootPath);
        var candidatePath = Path.GetFullPath(Path.Combine(normalizedRoot, fileName));
        if (!IsContained(normalizedRoot, candidatePath))
        {
            throw new InvalidDataException("A recording path points outside the recordings folder.");
        }

        return candidatePath;
    }

    public static bool IsContained(string rootPath, string candidatePath)
    {
        var normalizedRoot = NormalizeRoot(rootPath);
        var normalizedCandidate = Path.GetFullPath(candidatePath);
        var rootWithSeparator = Path.EndsInDirectorySeparator(normalizedRoot)
            ? normalizedRoot
            : $"{normalizedRoot}{Path.DirectorySeparatorChar}";
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return normalizedCandidate.StartsWith(rootWithSeparator, comparison);
    }

    public static bool PathsEqual(string firstPath, string secondPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(firstPath), Path.GetFullPath(secondPath), comparison);
    }
}
