using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Services.AI;

/// <summary>
/// Spawns WSR.Worker.exe inside a Windows Job Object (KILL_ON_JOB_CLOSE) at
/// BelowNormal priority with a scrubbed environment block and communicates over
/// stdin/stdout JSON-RPC so a native Whisper/GPU crash can never affect active
/// audio recording or the main WPF UI.
/// </summary>
public sealed class LocalWhisperWorkerClient
{
    private static readonly string[] ScrubbedSecretVariables =
    [
        "OPENAI_API_KEY",
        "ELEVENLABS_API_KEY",
        "AWS_ACCESS_KEY_ID",
        "AWS_SECRET_ACCESS_KEY",
        "CLOUDFLARE_API_TOKEN",
        "WSR_R2_ACCESS_KEY",
        "WSR_R2_SECRET_KEY"
    ];

    private static readonly JsonSerializerOptions NdJsonOptions = new(JsonDefaults.Options)
    {
        WriteIndented = false
    };

    private readonly string workerExecutablePath;

    public LocalWhisperWorkerClient(string? workerExecutablePath = null)
    {
        this.workerExecutablePath = string.IsNullOrWhiteSpace(workerExecutablePath)
            ? ResolveDefaultWorkerPath()
            : Path.GetFullPath(workerExecutablePath);
    }

    public string WorkerExecutablePath => workerExecutablePath;

    public static string ResolveDefaultWorkerPath() =>
        Path.Combine(AppContext.BaseDirectory, "WSR.Worker.exe");

    public async Task<bool> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(workerExecutablePath))
        {
            throw new FileNotFoundException(
                "Local Whisper worker (WSR.Worker.exe) was not found alongside the application.",
                workerExecutablePath);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = workerExecutablePath,
            Arguments = "--health",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var secretName in ScrubbedSecretVariables)
        {
            startInfo.Environment.Remove(secretName);
        }

        using var jobObject = new WindowsJobObject();
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            return false;
        }

        _ = jobObject.TryAssignProcess(process);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(stdout);
            return doc.RootElement.TryGetProperty("status", out var st) &&
                   string.Equals(st.GetString(), "ok", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return stdout.Contains("\"status\":\"ok\"", StringComparison.OrdinalIgnoreCase) ||
                   stdout.Contains("\"status\": \"ok\"", StringComparison.OrdinalIgnoreCase);
        }
    }

    public async Task<TranscribeResponse> TranscribeAsync(
        string audioPath,
        string modelPath,
        bool dualChannel = false,
        string? language = null,
        Action<double>? onProgress = null,
        CancellationToken cancellationToken = default,
        string? initialPrompt = null)
    {
        if (!File.Exists(workerExecutablePath))
        {
            throw new FileNotFoundException(
                "Local Whisper worker (WSR.Worker.exe) was not found alongside the application.",
                workerExecutablePath);
        }

        if (!File.Exists(modelPath))
        {
            throw new FileNotFoundException(
                "The selected local Whisper model is not downloaded yet. Download it in Settings > AI & Privacy.",
                modelPath);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = workerExecutablePath,
            Arguments = "--json-rpc",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        // Defense in depth: never let any cloud credential inherit into the AI worker.
        foreach (var secretName in ScrubbedSecretVariables)
        {
            startInfo.Environment.Remove(secretName);
        }

        using var jobObject = new WindowsJobObject();
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("Could not start WSR.Worker.exe.");
        }

        _ = jobObject.TryAssignProcess(process);
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch
        {
        }

        using var cancelRegistration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        });

        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var requestJson = JsonSerializer.Serialize(new
        {
            method = "transcribe",
            audioPath = Path.GetFullPath(audioPath),
            modelPath = Path.GetFullPath(modelPath),
            dualChannel,
            language = string.IsNullOrWhiteSpace(language) ? "auto" : language,
            prompt = string.IsNullOrWhiteSpace(initialPrompt) ? null : initialPrompt.Trim()
        }, NdJsonOptions);

        await process.StandardInput.WriteLineAsync(requestJson.AsMemory(), cancellationToken).ConfigureAwait(false);
        await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        process.StandardInput.Close();

        TranscribeResponse? result = null;
        string? workerError = null;
        while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
                if (type == "progress" && root.TryGetProperty("progress", out var prog))
                {
                    onProgress?.Invoke(Math.Clamp(prog.GetDouble(), 0, 1));
                }
                else if (type == "result")
                {
                    var text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                    var segments = root.TryGetProperty("segments", out var segs)
                        ? JsonSerializer.Deserialize<List<TranscriptSegment>>(segs.GetRawText(), JsonDefaults.Options) ?? []
                        : [];
                    result = new TranscribeResponse
                    {
                        Text = text,
                        Provider = AIProvider.LocalWhisper,
                        Segments = segments
                    };
                }
                else if (type == "error" && root.TryGetProperty("message", out var err))
                {
                    workerError = err.GetString();
                }
            }
            catch (JsonException)
            {
                // Ignore non-JSON diagnostic lines from native Whisper stderr/stdout.
            }
        }

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(workerError))
        {
            throw new InvalidOperationException($"Local Whisper failed: {workerError}");
        }

        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? $"exit code {process.ExitCode}" : stderr.Trim();
            throw new InvalidOperationException($"Local Whisper worker exited unexpectedly ({detail}).");
        }

        return result ?? throw new InvalidOperationException("Local Whisper worker exited without returning a transcript.");
    }
}
