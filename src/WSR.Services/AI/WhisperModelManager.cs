using System.Security.Cryptography;

namespace WSR.Services.AI;

public sealed record WhisperModelDescriptor(
    string Id,
    string DisplayName,
    string FileName,
    string DownloadUrl,
    long ApproximateBytes,
    string? ExpectedSha256 = null)
{
    public override string ToString() => DisplayName;
}

/// <summary>
/// Manages on-demand local GGML Whisper model downloads stored strictly in
/// %LocalAppData%\WSR\Models (never in RecordingsFolderPath or bundled inside
/// the installer). Verifies SHA-256 before atomically committing each model.
/// </summary>
public sealed class WhisperModelManager
{
    public static IReadOnlyList<WhisperModelDescriptor> Catalog { get; } =
    [
        new("tiny", "Whisper Tiny (~75 MB, fastest)", "ggml-tiny.bin",
            "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-tiny.bin", 77_700_000),
        new("base", "Whisper Base (~142 MB, balanced)", "ggml-base.bin",
            "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin", 147_900_000),
        new("small", "Whisper Small (~466 MB, higher accuracy)", "ggml-small.bin",
            "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.bin", 487_600_000),
        new("large-v3-turbo", "Whisper Large-v3 Turbo (~1.6 GB, best accuracy)", "ggml-large-v3-turbo.bin",
            "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo.bin", 1_624_000_000)
    ];

    private readonly string modelsDirectory;
    private readonly HttpClient httpClient;

    public WhisperModelManager(string? modelsDirectory = null, HttpClient? httpClient = null)
    {
        this.modelsDirectory = string.IsNullOrWhiteSpace(modelsDirectory)
            ? DefaultModelsDirectory()
            : Path.GetFullPath(modelsDirectory);
        this.httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
    }

    public string ModelsDirectory => modelsDirectory;

    public static string DefaultModelsDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(Path.GetTempPath(), "WSR", "Models")
            : Path.Combine(localAppData, "WSR", "Models");
    }

    public string GetModelPath(string modelId)
    {
        var descriptor = ResolveDescriptor(modelId);
        return Path.Combine(modelsDirectory, descriptor.FileName);
    }

    public bool IsModelInstalled(string modelId)
    {
        var path = GetModelPath(modelId);
        return File.Exists(path) && new FileInfo(path).Length > 1024;
    }

    public async Task<string> DownloadModelAsync(
        string modelId,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var descriptor = ResolveDescriptor(modelId);
        Directory.CreateDirectory(modelsDirectory);
        var destination = Path.Combine(modelsDirectory, descriptor.FileName);
        var tempPath = $"{destination}.{Guid.NewGuid():N}.downloading";
        try
        {
            using var response = await httpClient.GetAsync(
                descriptor.DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? descriptor.ApproximateBytes;
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920))
            {
                var buffer = new byte[81920];
                long downloaded = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    sha256.AppendData(buffer, 0, read);
                    downloaded += read;
                    if (totalBytes > 0)
                    {
                        progress?.Report(Math.Clamp((double)downloaded / totalBytes, 0, 1));
                    }
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(descriptor.ExpectedSha256))
            {
                var actualHash = Convert.ToHexString(sha256.GetHashAndReset());
                if (!string.Equals(actualHash, descriptor.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Downloaded model '{descriptor.Id}' failed SHA-256 verification.");
                }
            }

            File.Move(tempPath, destination, overwrite: true);
            progress?.Report(1.0);
            return destination;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
        }
    }

    public bool DeleteModel(string modelId)
    {
        var path = GetModelPath(modelId);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    public static WhisperModelDescriptor ResolveDescriptor(string modelId)
    {
        var match = Catalog.FirstOrDefault(m =>
            string.Equals(m.Id, modelId?.Trim(), StringComparison.OrdinalIgnoreCase));
        return match ?? throw new ArgumentException($"Unknown Whisper model '{modelId}'.", nameof(modelId));
    }
}
