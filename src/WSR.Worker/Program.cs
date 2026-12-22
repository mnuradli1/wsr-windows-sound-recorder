using System.Text;
using System.Text.Json;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Whisper.net;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;

Console.InputEncoding = Encoding.UTF8;
Console.OutputEncoding = Encoding.UTF8;

if (args.Any(a => string.Equals(a, "--health", StringComparison.OrdinalIgnoreCase)))
{
    WriteJson(new { type = "health", status = "ok", runtime = "whisper.net-cpu-vulkan" });
    return 0;
}

if (!args.Any(a => string.Equals(a, "--json-rpc", StringComparison.OrdinalIgnoreCase)))
{
    Console.Error.WriteLine("WSR.Worker must be launched with --json-rpc or --health.");
    return 2;
}

try
{
    var line = await Console.In.ReadLineAsync();
    if (string.IsNullOrWhiteSpace(line))
    {
        WriteJson(new { type = "error", message = "Empty JSON-RPC request." });
        return 1;
    }

    using var doc = JsonDocument.Parse(line);
    var root = doc.RootElement;
    var method = root.TryGetProperty("method", out var m) ? m.GetString() : null;
    if (!string.Equals(method, "transcribe", StringComparison.Ordinal))
    {
        WriteJson(new { type = "error", message = $"Unsupported worker method '{method}'." });
        return 1;
    }

    var audioPath = root.GetProperty("audioPath").GetString() ?? "";
    var modelPath = root.GetProperty("modelPath").GetString() ?? "";
    var dualChannel = root.TryGetProperty("dualChannel", out var dc) && dc.GetBoolean();
    var language = root.TryGetProperty("language", out var lang) ? lang.GetString() ?? "auto" : "auto";
    var initialPrompt = root.TryGetProperty("prompt", out var pr) ? pr.GetString() : null;

    if (!File.Exists(audioPath))
    {
        WriteJson(new { type = "error", message = $"Audio file not found: {audioPath}" });
        return 1;
    }

    if (!File.Exists(modelPath))
    {
        WriteJson(new { type = "error", message = $"Model file not found: {modelPath}" });
        return 1;
    }

    WriteJson(new { type = "progress", progress = 0.05 });

    using var factory = WhisperFactory.FromPath(modelPath);
    if (dualChannel && TryDecodeDualChannel16k(audioPath, out var leftSamples, out var rightSamples))
    {
        var meSegments = DualChannelTranscriptMerger.HasSpeechEnergy(leftSamples)
            ? await RunWhisperOnMonoAsync(factory, leftSamples, language, "Me", initialPrompt, p => WriteJson(new { type = "progress", progress = 0.1 + p * 0.4 }))
            : [];
        var remoteSegments = DualChannelTranscriptMerger.HasSpeechEnergy(rightSamples)
            ? await RunWhisperOnMonoAsync(factory, rightSamples, language, "Remote", initialPrompt, p => WriteJson(new { type = "progress", progress = 0.5 + p * 0.45 }))
            : [];

        var merged = DualChannelTranscriptMerger.MergeAndDeduplicateBleed(
            meSegments,
            remoteSegments,
            leftSamples,
            rightSamples,
            sampleRate: 16_000);
        var text = DualChannelTranscriptMerger.FormatCanonicalTranscript(merged);
        WriteJson(new { type = "progress", progress = 1.0 });
        WriteJson(new { type = "result", text, segments = merged });
        return 0;
    }

    var monoSamples = DecodeMono16k(audioPath);
    if (!DualChannelTranscriptMerger.HasSpeechEnergy(monoSamples))
    {
        WriteJson(new { type = "result", text = "", segments = Array.Empty<TranscriptSegment>() });
        return 0;
    }

    var segments = await RunWhisperOnMonoAsync(
        factory,
        monoSamples,
        language,
        speaker: "Speaker 1",
        initialPrompt,
        p => WriteJson(new { type = "progress", progress = 0.1 + p * 0.85 }));
    var plainText = string.Join("\n", segments.Select(s => s.Text.Trim()).Where(t => t.Length > 0));
    WriteJson(new { type = "progress", progress = 1.0 });
    WriteJson(new { type = "result", text = plainText, segments });
    return 0;
}
catch (Exception ex)
{
    WriteJson(new { type = "error", message = ex.Message });
    return 1;
}

static async Task<List<TranscriptSegment>> RunWhisperOnMonoAsync(
    WhisperFactory factory,
    float[] samples16k,
    string language,
    string speaker,
    string? initialPrompt,
    Action<double> onProgress)
{
    var builder = factory.CreateBuilder()
        .WithLanguage(string.IsNullOrWhiteSpace(language) ? "auto" : language)
        .WithProgressHandler(percent => onProgress(Math.Clamp(percent / 100.0, 0, 1)));
    if (!string.IsNullOrWhiteSpace(initialPrompt))
    {
        builder = builder.WithPrompt(initialPrompt);
    }

    using var processor = builder.Build();
    var segments = new List<TranscriptSegment>();
    await foreach (var result in processor.ProcessAsync(samples16k))
    {
        var text = result.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            continue;
        }

        segments.Add(new TranscriptSegment
        {
            Speaker = speaker,
            StartTime = result.Start.TotalSeconds,
            EndTime = result.End.TotalSeconds,
            Text = text
        });
    }

    return segments;
}

static float[] DecodeMono16k(string audioPath)
{
    using var reader = OpenReader(audioPath);
    ISampleProvider provider = reader.ToSampleProvider();
    if (provider.WaveFormat.Channels > 1)
    {
        provider = new AverageMonoProvider(provider);
    }

    if (provider.WaveFormat.SampleRate != 16_000)
    {
        provider = new WdlResamplingSampleProvider(provider, 16_000);
    }

    return ReadAllSamples(provider);
}

static bool TryDecodeDualChannel16k(string audioPath, out float[] left16k, out float[] right16k)
{
    using var reader = OpenReader(audioPath);
    var provider = reader.ToSampleProvider();
    if (provider.WaveFormat.Channels != 2)
    {
        left16k = [];
        right16k = [];
        return false;
    }

    ISampleProvider stereo = provider.WaveFormat.SampleRate != 16_000
        ? new WdlResamplingSampleProvider(provider, 16_000)
        : provider;

    var interleaved = ReadAllSamples(stereo);
    var frames = interleaved.Length / 2;
    left16k = new float[frames];
    right16k = new float[frames];
    for (var i = 0; i < frames; i++)
    {
        left16k[i] = interleaved[i * 2];
        right16k[i] = interleaved[i * 2 + 1];
    }

    return frames > 0;
}

static WaveStream OpenReader(string audioPath)
{
    // Pure-managed WaveFileReader for .wav works 100% offline even on Windows N/KN
    // without Media Foundation installed. M4A/MP3 use MediaFoundationReader.
    if (Path.GetExtension(audioPath).Equals(".wav", StringComparison.OrdinalIgnoreCase))
    {
        return new WaveFileReader(audioPath);
    }

    return new MediaFoundationReader(audioPath);
}

static float[] ReadAllSamples(ISampleProvider provider)
{
    var list = new List<float>(provider.WaveFormat.SampleRate * 10);
    var buffer = new float[16_384];
    int read;
    while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
    {
        for (var i = 0; i < read; i++)
        {
            list.Add(buffer[i]);
        }
    }

    return list.ToArray();
}

static void WriteJson<T>(T value)
{
    var compactOptions = new JsonSerializerOptions(JsonDefaults.Options)
    {
        WriteIndented = false
    };
    Console.Out.WriteLine(JsonSerializer.Serialize(value, compactOptions));
    Console.Out.Flush();
}

sealed class AverageMonoProvider(ISampleProvider source) : ISampleProvider
{
    private readonly int channels = source.WaveFormat.Channels;
    private float[] scratch = [];

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);

    public int Read(float[] buffer, int offset, int count)
    {
        var needed = checked(count * channels);
        if (scratch.Length < needed)
        {
            scratch = new float[needed];
        }

        var read = source.Read(scratch, 0, needed);
        var frames = read / channels;
        for (var frame = 0; frame < frames; frame++)
        {
            var sum = 0f;
            var baseIdx = frame * channels;
            for (var c = 0; c < channels; c++)
            {
                sum += scratch[baseIdx + c];
            }

            buffer[offset + frame] = Math.Clamp(sum / channels, -1f, 1f);
        }

        return frames;
    }
}
