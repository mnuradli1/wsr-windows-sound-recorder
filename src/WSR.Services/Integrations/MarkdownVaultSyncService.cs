using System.Text;
using System.Text.RegularExpressions;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Services.Integrations;

public sealed record VaultSyncReport(
    int ExportedCount,
    int ImportedUpdatesCount,
    int CreatedStandaloneNotesCount,
    string SummaryMessage);

/// <summary>
/// True 2-way Markdown / Obsidian vault synchronization using standard YAML
/// frontmatter (wsr_id, title, date, folder, pinned, favorite, tags, audio) and
/// structured ## My Notes / ## Summary / ## Transcript sections.
/// - Exports WSR notes/meetings newer than their vault .md counterparts.
/// - Imports edits made externally in Obsidian/VS Code back into WSR metadata
///   and summary sidecars when the vault .md file has a newer LastWriteTimeUtc.
/// - Creates new standalone WSR notes for newly created vault .md files when
///   they carry a valid title/body (never silently deletes user files).
/// </summary>
public sealed class MarkdownVaultSyncService
{
    public VaultSyncReport Sync(RecordingLibrary library, string vaultFolderPath)
    {
        ArgumentNullException.ThrowIfNull(library);
        if (string.IsNullOrWhiteSpace(vaultFolderPath))
        {
            throw new ArgumentException("Configure an Obsidian / Markdown Vault folder first.", nameof(vaultFolderPath));
        }

        var vaultRoot = Path.GetFullPath(vaultFolderPath.Trim());
        Directory.CreateDirectory(vaultRoot);

        var wsrItems = library.LoadRecordings().ToList();
        var byId = wsrItems.ToDictionary(r => r.Id);
        var byTitle = wsrItems
            .GroupBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var exported = 0;
        var importedUpdates = 0;
        var createdStandalone = 0;
        var handledIds = new HashSet<Guid>();

        // 1. Scan existing Markdown files in vault (supports subfolders matching FolderName)
        foreach (var mdPath in Directory.EnumerateFiles(vaultRoot, "*.md", SearchOption.AllDirectories))
        {
            var fileName = Path.GetFileName(mdPath);
            if (fileName.StartsWith(".", StringComparison.Ordinal))
            {
                continue;
            }

            string content;
            try { content = File.ReadAllText(mdPath, Encoding.UTF8); }
            catch { continue; }

            var parsed = ParseVaultMarkdown(content, Path.GetFileNameWithoutExtension(mdPath));
            RecordingItem? matched = null;
            if (parsed.WsrId is { } id && byId.TryGetValue(id, out var idMatch))
            {
                matched = idMatch;
            }
            else if (!string.IsNullOrWhiteSpace(parsed.Title) && byTitle.TryGetValue(parsed.Title, out var titleMatch))
            {
                matched = titleMatch;
            }

            if (matched is not null)
            {
                handledIds.Add(matched.Id);
                var fileWriteUtc = File.GetLastWriteTimeUtc(mdPath);
                var wsrWriteUtc = matched.Metadata.UpdatedAt.UtcDateTime;

                if (fileWriteUtc > wsrWriteUtc.AddSeconds(2))
                {
                    // Vault file is newer -> pull edits back into WSR!
                    var metaChanged = false;
                    if (parsed.ManualNotes is not null &&
                        !string.Equals(matched.Metadata.ManualNotes ?? "", parsed.ManualNotes, StringComparison.Ordinal))
                    {
                        matched.Metadata.ManualNotes = string.IsNullOrWhiteSpace(parsed.ManualNotes) ? null : parsed.ManualNotes;
                        metaChanged = true;
                    }

                    if (parsed.Tags is { Count: > 0 })
                    {
                        matched.Metadata.Tags = parsed.Tags;
                        metaChanged = true;
                    }

                    if (parsed.FolderName is not null)
                    {
                        matched.Metadata.FolderName = string.IsNullOrWhiteSpace(parsed.FolderName) ? null : parsed.FolderName;
                        metaChanged = true;
                    }

                    if (parsed.IsPinned.HasValue && matched.Metadata.IsPinned != parsed.IsPinned.Value)
                    {
                        matched.Metadata.IsPinned = parsed.IsPinned.Value;
                        metaChanged = true;
                    }

                    if (parsed.IsFavorite.HasValue && matched.Metadata.IsFavorite != parsed.IsFavorite.Value)
                    {
                        matched.Metadata.IsFavorite = parsed.IsFavorite.Value;
                        metaChanged = true;
                    }

                    if (metaChanged)
                    {
                        _ = library.UpdateMetadata(matched);
                    }

                    if (!string.IsNullOrWhiteSpace(parsed.SummaryMarkdown))
                    {
                        var existingSummary = File.Exists(matched.SummaryPath) ? File.ReadAllText(matched.SummaryPath, Encoding.UTF8) : "";
                        if (!string.Equals(existingSummary.Trim(), parsed.SummaryMarkdown.Trim(), StringComparison.Ordinal))
                        {
                            library.WriteSummary(parsed.SummaryMarkdown, matched);
                        }
                    }

                    importedUpdates++;
                }
                else if (wsrWriteUtc > fileWriteUtc.AddSeconds(2))
                {
                    // WSR is newer -> push updated markdown to vault!
                    WriteVaultMarkdown(mdPath, matched);
                    exported++;
                }
            }
            else if (parsed.HasWsrFrontmatter || !string.IsNullOrWhiteSpace(parsed.ManualNotes))
            {
                // Newly authored external Markdown note -> import into WSR as standalone note
                var relativeDir = Path.GetRelativePath(vaultRoot, Path.GetDirectoryName(mdPath) ?? vaultRoot);
                var folder = !string.IsNullOrWhiteSpace(parsed.FolderName)
                    ? parsed.FolderName
                    : (relativeDir == "." ? "Vault" : relativeDir.Split(Path.DirectorySeparatorChar)[0]);
                var created = library.CreateStandaloneNote(
                    parsed.Title,
                    folder,
                    parsed.ManualNotes,
                    parsed.Tags);
                if (!string.IsNullOrWhiteSpace(parsed.SummaryMarkdown))
                {
                    library.WriteSummary(parsed.SummaryMarkdown, created);
                }

                // Stamp wsr_id back into the vault file so future syncs match by immutable ID
                WriteVaultMarkdown(mdPath, created);
                handledIds.Add(created.Id);
                createdStandalone++;
            }
        }

        // 2. Export any WSR notes/meetings that don't yet exist in the vault
        foreach (var item in wsrItems)
        {
            if (handledIds.Contains(item.Id))
            {
                continue;
            }

            var targetDir = item.HasFolder
                ? Path.Combine(vaultRoot, FileNameSanitizer.SanitizedBaseName(item.FolderName))
                : vaultRoot;
            Directory.CreateDirectory(targetDir);
            var safeFileName = FileNameSanitizer.SanitizedBaseName(item.DisplayName) + ".md";
            var targetPath = Path.Combine(targetDir, safeFileName);
            WriteVaultMarkdown(targetPath, item);
            exported++;
        }

        var msg = $"2-Way Vault Sync complete: {exported} exported, {importedUpdates} updated from vault, {createdStandalone} new note(s) imported.";
        return new VaultSyncReport(exported, importedUpdates, createdStandalone, msg);
    }

    public static string BuildVaultMarkdown(RecordingItem item, string? summaryMarkdown, string? transcriptText)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"wsr_id: {item.Id:D}");
        sb.AppendLine($"title: \"{EscapeYaml(item.DisplayName)}\"");
        sb.AppendLine($"date: {item.StartedAt:yyyy-MM-ddTHH:mm:sszzz}");
        sb.AppendLine($"folder: \"{EscapeYaml(item.FolderName)}\"");
        sb.AppendLine($"pinned: {(item.IsPinned ? "true" : "false")}");
        sb.AppendLine($"favorite: {(item.Metadata.IsFavorite ? "true" : "false")}");
        sb.AppendLine($"note_only: {(item.IsNoteOnly ? "true" : "false")}");
        var tags = item.Metadata.Tags?.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim().TrimStart('#')).ToList() ?? [];
        sb.AppendLine($"tags: [{string.Join(", ", tags)}]");
        if (!item.IsNoteOnly)
        {
            sb.AppendLine($"audio: \"{EscapeYaml(item.Metadata.AudioFileName)}\"");
        }
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine($"# {item.DisplayName}");
        sb.AppendLine();

        sb.AppendLine("## My Notes");
        sb.AppendLine(string.IsNullOrWhiteSpace(item.Metadata.ManualNotes) ? "" : item.Metadata.ManualNotes.Trim());
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(summaryMarkdown))
        {
            sb.AppendLine("## AI Summary");
            sb.AppendLine(summaryMarkdown.Trim());
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(transcriptText))
        {
            sb.AppendLine("## Transcript");
            sb.AppendLine(transcriptText.Trim());
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static ParsedVaultNote ParseVaultMarkdown(string content, string fallbackTitle)
    {
        var normalized = (content ?? "").Replace("\r\n", "\n");
        Guid? wsrId = null;
        var title = fallbackTitle;
        string? folder = null;
        bool? pinned = null;
        bool? favorite = null;
        List<string>? tags = null;
        var hasWsrFrontmatter = false;
        var body = normalized;

        if (normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            var endIdx = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
            if (endIdx > 0)
            {
                var fm = normalized[4..endIdx];
                body = normalized[(endIdx + 5)..];
                foreach (var line in fm.Split('\n'))
                {
                    var colon = line.IndexOf(':');
                    if (colon <= 0)
                    {
                        continue;
                    }

                    var key = line[..colon].Trim().ToLowerInvariant();
                    var val = line[(colon + 1)..].Trim().Trim('"');
                    switch (key)
                    {
                        case "wsr_id":
                            if (Guid.TryParse(val, out var parsedGuid))
                            {
                                wsrId = parsedGuid;
                                hasWsrFrontmatter = true;
                            }
                            break;
                        case "title" when !string.IsNullOrWhiteSpace(val):
                            title = val;
                            break;
                        case "folder":
                            folder = val;
                            break;
                        case "pinned" when bool.TryParse(val, out var p):
                            pinned = p;
                            break;
                        case "favorite" when bool.TryParse(val, out var f):
                            favorite = f;
                            break;
                        case "tags":
                            var inner = val.Trim('[', ']');
                            tags = inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                .Select(t => t.Trim('"', '\'', '#'))
                                .Where(t => !string.IsNullOrWhiteSpace(t))
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();
                            break;
                    }
                }
            }
        }

        var notesSection = ExtractSection(body, "## My Notes");
        var summarySection = ExtractSection(body, "## AI Summary");
        if (notesSection is null && summarySection is null)
        {
            // Plain markdown note created directly in Obsidian without WSR headings
            var stripped = Regex.Replace(body.Trim(), @"^#\s+.+\n*", "");
            notesSection = stripped.Trim();
        }

        return new ParsedVaultNote(wsrId, title, folder, pinned, favorite, tags, notesSection, summarySection, hasWsrFrontmatter);
    }

    private static void WriteVaultMarkdown(string path, RecordingItem item)
    {
        var summary = File.Exists(item.SummaryPath) ? File.ReadAllText(item.SummaryPath, Encoding.UTF8) : "";
        var transcript = File.Exists(item.TranscriptPath) ? File.ReadAllText(item.TranscriptPath, Encoding.UTF8) : "";
        var markdown = BuildVaultMarkdown(item, summary, transcript);
        File.WriteAllText(path, markdown, Encoding.UTF8);
    }

    private static string? ExtractSection(string body, string heading)
    {
        var idx = body.IndexOf(heading, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }

        var contentStart = body.IndexOf('\n', idx);
        if (contentStart < 0)
        {
            return "";
        }

        contentStart++;
        var nextHeading = Regex.Match(body[contentStart..], @"(?m)^##\s+(?:My Notes|AI Summary|Transcript)\s*$");
        var section = nextHeading.Success
            ? body.Substring(contentStart, nextHeading.Index)
            : body[contentStart..];
        return section.Trim();
    }

    private static string EscapeYaml(string value) =>
        (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");

    public sealed record ParsedVaultNote(
        Guid? WsrId,
        string Title,
        string? FolderName,
        bool? IsPinned,
        bool? IsFavorite,
        List<string>? Tags,
        string? ManualNotes,
        string? SummaryMarkdown,
        bool HasWsrFrontmatter);
}
