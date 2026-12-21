using System.Net.Http.Headers;
using System.Text.Json;

namespace WSR.Services.Updates;

public sealed record AppUpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string ReleaseNotes,
    string? DownloadUrl,
    string StatusMessage);

/// <summary>
/// Checks GitHub Releases for newer WSR versions, compares SemVer cleanly,
/// and surfaces download URLs and release notes without silently executing anything.
/// </summary>
public sealed class GitHubReleaseUpdateService
{
    public const string DefaultRepository = "mnuradli1/wsr-windows-sound-recorder";

    private readonly HttpClient httpClient;
    private readonly Func<bool> isLocalOnlyMode;
    private readonly string repository;

    public GitHubReleaseUpdateService(
        HttpClient? httpClient = null,
        Func<bool>? isLocalOnlyMode = null,
        string repository = DefaultRepository)
    {
        this.httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        this.isLocalOnlyMode = isLocalOnlyMode ?? (() => false);
        this.repository = string.IsNullOrWhiteSpace(repository) ? DefaultRepository : repository;
    }

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(
        string currentVersion,
        CancellationToken cancellationToken = default)
    {
        var normalizedCurrent = NormalizeVersionString(currentVersion);
        if (isLocalOnlyMode())
        {
            return new AppUpdateCheckResult(
                false,
                normalizedCurrent,
                normalizedCurrent,
                $"https://github.com/{repository}/releases",
                "",
                null,
                "Update checks are paused while Local-Only Mode is active.");
        }

        var apiUrl = $"https://api.github.com/repos/{repository}/releases/latest";
        using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("WSR-Windows-Sound-Recorder", normalizedCurrent));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new AppUpdateCheckResult(
                false,
                normalizedCurrent,
                normalizedCurrent,
                $"https://github.com/{repository}/releases",
                "",
                null,
                $"You are on WSR v{normalizedCurrent}. No GitHub Releases have been published yet.");
        }

        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseLatestReleaseResponse(json, normalizedCurrent, repository);
    }

    public static AppUpdateCheckResult ParseLatestReleaseResponse(
        string json,
        string currentVersion,
        string repository = DefaultRepository)
    {
        var normalizedCurrent = NormalizeVersionString(currentVersion);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
        var htmlUrl = root.TryGetProperty("html_url", out var urlEl)
            ? urlEl.GetString() ?? $"https://github.com/{repository}/releases"
            : $"https://github.com/{repository}/releases";
        var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";

        string? downloadUrl = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
                var url = asset.TryGetProperty("browser_download_url", out var dlEl) ? dlEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                if (name.Contains("setup", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = url;
                    break;
                }

                if (downloadUrl is null && name.Contains("win-x64", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = url;
                }
            }
        }

        var normalizedLatest = NormalizeVersionString(tag);
        var updateAvailable = IsNewerVersion(normalizedCurrent, normalizedLatest);
        var status = updateAvailable
            ? $"Update available: v{normalizedLatest} (current: v{normalizedCurrent})."
            : $"WSR v{normalizedCurrent} is up to date.";

        return new AppUpdateCheckResult(
            updateAvailable,
            normalizedCurrent,
            string.IsNullOrWhiteSpace(normalizedLatest) ? normalizedCurrent : normalizedLatest,
            htmlUrl,
            body.Trim(),
            downloadUrl,
            status);
    }

    public static bool IsNewerVersion(string currentVersion, string candidateVersion)
    {
        if (!TryParseSemVer(currentVersion, out var current) || !TryParseSemVer(candidateVersion, out var candidate))
        {
            return false;
        }

        return candidate > current;
    }

    public static string NormalizeVersionString(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return "0.0.0";
        }

        var clean = version.Trim().TrimStart('v', 'V');
        var plusIndex = clean.IndexOf('+');
        if (plusIndex >= 0)
        {
            clean = clean[..plusIndex];
        }

        var dashIndex = clean.IndexOf('-');
        if (dashIndex >= 0)
        {
            clean = clean[..dashIndex];
        }

        return clean;
    }

    private static bool TryParseSemVer(string version, out Version parsed)
    {
        var normalized = NormalizeVersionString(version);
        if (Version.TryParse(normalized, out var v))
        {
            parsed = new Version(
                Math.Max(0, v.Major),
                Math.Max(0, v.Minor),
                Math.Max(0, v.Build));
            return true;
        }

        parsed = new Version(0, 0, 0);
        return false;
    }
}
