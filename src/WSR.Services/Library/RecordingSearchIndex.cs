using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Services.Library;

public sealed record RecordingSearchHit(
    Guid RecordingId,
    string Snippet,
    double Rank,
    double? MatchedTimestampSeconds = null);

/// <summary>
/// Rebuildable SQLite FTS5 search cache stored strictly outside RecordingsFolderPath
/// (%LocalAppData%\WSR\Index\&lt;sha256(folder)&gt;.db) so cloud-synced folders
/// (OneDrive/Dropbox/SMB) never corrupt SQLite WAL files. Plain files remain the
/// sole source of truth; on any corruption or schema mismatch the DB is deleted
/// and rebuilt automatically.
/// </summary>
public sealed class RecordingSearchIndex : IDisposable
{
    private const int CurrentIndexSchemaVersion = 1;
    private readonly string databasePath;
    private readonly object sync = new();
    private bool disposed;

    public RecordingSearchIndex(string libraryFolderPath, string? indexDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryFolderPath);
        var normalizedFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryFolderPath));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedFolder.ToLowerInvariant()))).ToLowerInvariant();
        var root = string.IsNullOrWhiteSpace(indexDirectory)
            ? DefaultIndexDirectory()
            : Path.GetFullPath(indexDirectory);
        Directory.CreateDirectory(root);
        databasePath = Path.Combine(root, $"{hash[..24]}.db");
    }

    public string DatabasePath => databasePath;

    public static string DefaultIndexDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(Path.GetTempPath(), "WSR", "Index")
            : Path.Combine(localAppData, "WSR", "Index");
    }

    public void Sync(IReadOnlyList<RecordingItem> recordings)
    {
        ArgumentNullException.ThrowIfNull(recordings);
        lock (sync)
        {
            if (disposed)
            {
                return;
            }

            ExecuteWithCorruptionRecovery(() => SyncCore(recordings));
        }
    }

    public IReadOnlyList<RecordingSearchHit> Search(string query, int limit = 200)
    {
        var trimmed = query?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed) || limit <= 0)
        {
            return [];
        }

        lock (sync)
        {
            if (disposed || !File.Exists(databasePath))
            {
                return [];
            }

            return ExecuteWithCorruptionRecovery(() => SearchCore(trimmed, limit), fallbackOnRebuild: []);
        }
    }

    public void Invalidate(Guid recordingId)
    {
        lock (sync)
        {
            if (disposed || !File.Exists(databasePath))
            {
                return;
            }

            try
            {
                using var connection = OpenConnection();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "UPDATE recording_meta SET stamp = '' WHERE recording_id = $id;";
                cmd.Parameters.AddWithValue("$id", recordingId.ToString("N"));
                cmd.ExecuteNonQuery();
            }
            catch (SqliteException)
            {
                ResetDatabaseFiles();
            }
        }
    }

    public void Clear()
    {
        lock (sync)
        {
            ResetDatabaseFiles();
        }
    }

    private void SyncCore(IReadOnlyList<RecordingItem> recordings)
    {
        using var connection = OpenConnection();
        EnsureSchema(connection);

        var existingStamps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT recording_id, stamp FROM recording_meta;";
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                existingStamps[reader.GetString(0)] = reader.GetString(1);
            }
        }

        var currentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var transaction = connection.BeginTransaction();

        foreach (var recording in recordings)
        {
            var idKey = recording.Id.ToString("N");
            currentIds.Add(idKey);
            var stamp = ComputeRecordingStamp(recording);
            if (existingStamps.TryGetValue(idKey, out var cachedStamp) &&
                string.Equals(cachedStamp, stamp, StringComparison.Ordinal))
            {
                continue;
            }

            var transcript = ReadSmallTextOrEmpty(recording.TranscriptPath);
            var summaryFile = ReadSmallTextOrEmpty(recording.SummaryPath);
            var summary = string.Join(
                "\n",
                new[] { recording.FolderName, recording.TagsDisplay, recording.Metadata.ManualNotes ?? "", summaryFile }
                    .Where(part => !string.IsNullOrWhiteSpace(part)));
            var (speakersText, segmentsJson) = ReadSegmentsSummary(recording.TranscriptSegmentsPath);

            DeleteRecordingLocked(connection, transaction, idKey);

            using (var metaInsert = connection.CreateCommand())
            {
                metaInsert.Transaction = transaction;
                metaInsert.CommandText = """
                    INSERT INTO recording_meta (recording_id, stamp, display_name, source, segments_json)
                    VALUES ($id, $stamp, $name, $source, $segments);
                    """;
                metaInsert.Parameters.AddWithValue("$id", idKey);
                metaInsert.Parameters.AddWithValue("$stamp", stamp);
                metaInsert.Parameters.AddWithValue("$name", recording.DisplayName);
                metaInsert.Parameters.AddWithValue("$source", recording.Source.ToDisplayName());
                metaInsert.Parameters.AddWithValue("$segments", segmentsJson);
                metaInsert.ExecuteNonQuery();
            }

            using (var ftsInsert = connection.CreateCommand())
            {
                ftsInsert.Transaction = transaction;
                ftsInsert.CommandText = """
                    INSERT INTO recording_fts (recording_id, display_name, source, speakers, transcript, summary)
                    VALUES ($id, $name, $source, $speakers, $transcript, $summary);
                    """;
                ftsInsert.Parameters.AddWithValue("$id", idKey);
                ftsInsert.Parameters.AddWithValue("$name", recording.DisplayName);
                ftsInsert.Parameters.AddWithValue("$source", recording.Source.ToDisplayName());
                ftsInsert.Parameters.AddWithValue("$speakers", speakersText);
                ftsInsert.Parameters.AddWithValue("$transcript", transcript);
                ftsInsert.Parameters.AddWithValue("$summary", summary);
                ftsInsert.ExecuteNonQuery();
            }
        }

        foreach (var staleId in existingStamps.Keys.Where(id => !currentIds.Contains(id)))
        {
            DeleteRecordingLocked(connection, transaction, staleId);
        }

        transaction.Commit();
    }

    private IReadOnlyList<RecordingSearchHit> SearchCore(string query, int limit)
    {
        using var connection = OpenConnection();
        EnsureSchema(connection);

        var hits = new Dictionary<Guid, RecordingSearchHit>();
        var ftsExpression = BuildFtsQuery(query);
        if (!string.IsNullOrEmpty(ftsExpression))
        {
            using var ftsCmd = connection.CreateCommand();
            ftsCmd.CommandText = """
                SELECT f.recording_id,
                       snippet(recording_fts, 4, '[', ']', '...', 18) AS transcript_snippet,
                       snippet(recording_fts, 5, '[', ']', '...', 18) AS summary_snippet,
                       bm25(recording_fts, 0.0, 4.0, 1.0, 2.0, 1.0, 1.5) AS rank,
                       m.segments_json
                FROM recording_fts f
                JOIN recording_meta m ON m.recording_id = f.recording_id
                WHERE recording_fts MATCH $query
                ORDER BY rank
                LIMIT $limit;
                """;
            ftsCmd.Parameters.AddWithValue("$query", ftsExpression);
            ftsCmd.Parameters.AddWithValue("$limit", limit);

            using var reader = ftsCmd.ExecuteReader();
            while (reader.Read())
            {
                if (!Guid.TryParseExact(reader.GetString(0), "N", out var id))
                {
                    continue;
                }

                var transcriptSnippet = reader.IsDBNull(1) ? "" : reader.GetString(1);
                var summarySnippet = reader.IsDBNull(2) ? "" : reader.GetString(2);
                var snippet = !string.IsNullOrWhiteSpace(transcriptSnippet)
                    ? transcriptSnippet
                    : summarySnippet;
                var rank = reader.IsDBNull(3) ? 0 : reader.GetDouble(3);
                var segmentsJson = reader.IsDBNull(4) ? "" : reader.GetString(4);
                var timestamp = FindMatchedSegmentTimestamp(segmentsJson, query);
                hits[id] = new RecordingSearchHit(id, snippet, rank, timestamp);
            }
        }

        // Substring fallback (for mid-word fragments or punctuation-only tokens that FTS5 skips)
        if (hits.Count < limit)
        {
            using var likeCmd = connection.CreateCommand();
            likeCmd.CommandText = """
                SELECT f.recording_id, m.segments_json
                FROM recording_fts f
                JOIN recording_meta m ON m.recording_id = f.recording_id
                WHERE f.display_name LIKE $like ESCAPE '\'
                   OR f.source LIKE $like ESCAPE '\'
                   OR f.speakers LIKE $like ESCAPE '\'
                   OR f.transcript LIKE $like ESCAPE '\'
                   OR f.summary LIKE $like ESCAPE '\'
                LIMIT $limit;
                """;
            likeCmd.Parameters.AddWithValue("$like", $"%{EscapeLike(query)}%");
            likeCmd.Parameters.AddWithValue("$limit", limit);
            using var reader = likeCmd.ExecuteReader();
            while (reader.Read())
            {
                if (!Guid.TryParseExact(reader.GetString(0), "N", out var id) || hits.ContainsKey(id))
                {
                    continue;
                }

                var segmentsJson = reader.IsDBNull(1) ? "" : reader.GetString(1);
                var timestamp = FindMatchedSegmentTimestamp(segmentsJson, query);
                hits[id] = new RecordingSearchHit(id, "", 1000.0, timestamp);
            }
        }

        return hits.Values.OrderBy(hit => hit.Rank).ToList();
    }

    private void ExecuteWithCorruptionRecovery(Action action)
    {
        try
        {
            action();
        }
        catch (SqliteException)
        {
            ResetDatabaseFiles();
            action();
        }
    }

    private T ExecuteWithCorruptionRecovery<T>(Func<T> action, T fallbackOnRebuild)
    {
        try
        {
            return action();
        }
        catch (SqliteException)
        {
            ResetDatabaseFiles();
            return fallbackOnRebuild;
        }
    }

    private SqliteConnection OpenConnection()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath) ?? ".");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 3000;";
            pragma.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void EnsureSchema(SqliteConnection connection)
    {
        using var versionCmd = connection.CreateCommand();
        versionCmd.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(versionCmd.ExecuteScalar() ?? 0);
        if (version != 0 && version != CurrentIndexSchemaVersion)
        {
            using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TABLE IF EXISTS recording_fts; DROP TABLE IF EXISTS recording_meta;";
            drop.ExecuteNonQuery();
        }

        using var create = connection.CreateCommand();
        create.CommandText = $"""
            CREATE TABLE IF NOT EXISTS recording_meta (
                recording_id TEXT PRIMARY KEY,
                stamp TEXT NOT NULL,
                display_name TEXT NOT NULL,
                source TEXT NOT NULL,
                segments_json TEXT NOT NULL
            );
            CREATE VIRTUAL TABLE IF NOT EXISTS recording_fts USING fts5(
                recording_id UNINDEXED,
                display_name,
                source,
                speakers,
                transcript,
                summary,
                tokenize = 'unicode61'
            );
            PRAGMA user_version = {CurrentIndexSchemaVersion};
            """;
        create.ExecuteNonQuery();
    }

    private static void DeleteRecordingLocked(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string recordingId)
    {
        using var deleteMeta = connection.CreateCommand();
        deleteMeta.Transaction = transaction;
        deleteMeta.CommandText = "DELETE FROM recording_meta WHERE recording_id = $id;";
        deleteMeta.Parameters.AddWithValue("$id", recordingId);
        deleteMeta.ExecuteNonQuery();

        using var deleteFts = connection.CreateCommand();
        deleteFts.Transaction = transaction;
        deleteFts.CommandText = "DELETE FROM recording_fts WHERE recording_id = $id;";
        deleteFts.Parameters.AddWithValue("$id", recordingId);
        deleteFts.ExecuteNonQuery();
    }

    private void ResetDatabaseFiles()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = databasePath + suffix;
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }
    }

    private static string ComputeRecordingStamp(RecordingItem recording)
    {
        return string.Join("|",
            recording.DisplayName,
            recording.Source.ToWireValue(),
            recording.Metadata.UpdatedAt.UtcTicks,
            FileStamp(recording.TranscriptPath),
            FileStamp(recording.TranscriptSegmentsPath),
            FileStamp(recording.SummaryPath));
    }

    private static string FileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            info.Refresh();
            return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "-";
        }
        catch
        {
            return "-";
        }
    }

    private static string ReadSmallTextOrEmpty(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 2_000_000)
            {
                return "";
            }

            return File.ReadAllText(path);
        }
        catch
        {
            return "";
        }
    }

    private static (string SpeakersText, string CompactSegmentsJson) ReadSegmentsSummary(string segmentsPath)
    {
        try
        {
            if (!File.Exists(segmentsPath))
            {
                return ("", "[]");
            }

            var json = File.ReadAllText(segmentsPath);
            var segments = JsonSerializer.Deserialize<List<TranscriptSegment>>(json, JsonDefaults.Options);
            if (segments is null || segments.Count == 0)
            {
                return ("", "[]");
            }

            var speakers = string.Join(
                " ",
                segments
                    .Select(s => s.Speaker)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase));
            var compact = segments
                .Select(s => new CompactSegment(s.Speaker, s.StartTime, s.Text))
                .ToList();
            return (speakers, JsonSerializer.Serialize(compact, JsonDefaults.Options));
        }
        catch
        {
            return ("", "[]");
        }
    }

    private static double? FindMatchedSegmentTimestamp(string segmentsJson, string query)
    {
        if (string.IsNullOrWhiteSpace(segmentsJson) || segmentsJson == "[]")
        {
            return null;
        }

        try
        {
            var segments = JsonSerializer.Deserialize<List<CompactSegment>>(segmentsJson, JsonDefaults.Options);
            var match = segments?.FirstOrDefault(s =>
                (s.Text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
                (s.Speaker?.Contains(query, StringComparison.OrdinalIgnoreCase) == true));
            return match?.StartTime;
        }
        catch
        {
            return null;
        }
    }

    private static string BuildFtsQuery(string query)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        foreach (var ch in query)
        {
            if (char.IsLetterOrDigit(ch))
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        if (tokens.Count == 0)
        {
            return "";
        }

        return string.Join(" AND ", tokens.Select(t => $"\"{t.Replace("\"", "\"\"")}\"*"));
    }

    private static string EscapeLike(string value) =>
        value.Replace(@"\", @"\\", StringComparison.Ordinal)
             .Replace("%", @"\%", StringComparison.Ordinal)
             .Replace("_", @"\_", StringComparison.Ordinal);

    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
            SqliteConnection.ClearAllPools();
        }
    }

    private sealed record CompactSegment(string Speaker, double? StartTime, string Text);
}
