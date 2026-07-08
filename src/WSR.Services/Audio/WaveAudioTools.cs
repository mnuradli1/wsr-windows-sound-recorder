using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace WSR.Services.Audio;

public static class WaveAudioTools
{
    public static void ConcatenateToWave(IReadOnlyList<string> inputPaths, string outputPath)
    {
        var existingInputs = inputPaths.Where(File.Exists).ToList();
        if (existingInputs.Count == 0)
        {
            throw new InvalidOperationException("No recording segments were available to save.");
        }

        if (existingInputs.Count == 1)
        {
            File.Copy(existingInputs[0], outputPath, overwrite: true);
            return;
        }

        using var firstReader = new AudioFileReader(existingInputs[0]);
        var outputFormat = firstReader.WaveFormat;
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
        if (File.Exists(outputPath))
        {
            File.Delete(outputPath);
        }

        using var writer = new WaveFileWriter(outputPath, outputFormat);
        WriteReader(firstReader, writer);

        foreach (var path in existingInputs.Skip(1))
        {
            using var reader = new AudioFileReader(path);
            ISampleProvider provider = reader;
            if (!reader.WaveFormat.Equals(outputFormat))
            {
                provider = ConvertFormat(reader, outputFormat);
            }

            WriteProvider(provider, writer);
        }
    }

    public static void TrimToWave(string inputPath, string outputPath, double startSeconds, double endSeconds)
    {
        using var reader = new AudioFileReader(inputPath);
        var safeStart = Math.Clamp(startSeconds, 0, Math.Max(0, reader.TotalTime.TotalSeconds));
        var safeEnd = endSeconds <= 0
            ? reader.TotalTime.TotalSeconds
            : Math.Clamp(endSeconds, safeStart, reader.TotalTime.TotalSeconds);
        var duration = Math.Max(0, safeEnd - safeStart);
        if (duration <= 0)
        {
            throw new InvalidOperationException("Trim range is empty.");
        }

        reader.CurrentTime = TimeSpan.FromSeconds(safeStart);
        var offset = new OffsetSampleProvider(reader)
        {
            Take = TimeSpan.FromSeconds(duration)
        };

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
        if (File.Exists(outputPath))
        {
            File.Delete(outputPath);
        }

        WaveFileWriter.CreateWaveFile16(outputPath, offset);
    }

    private static ISampleProvider ConvertFormat(AudioFileReader reader, WaveFormat targetFormat)
    {
        ISampleProvider provider = reader;
        if (provider.WaveFormat.Channels == 1 && targetFormat.Channels == 2)
        {
            provider = new MonoToStereoSampleProvider(provider);
        }
        else if (provider.WaveFormat.Channels == 2 && targetFormat.Channels == 1)
        {
            provider = new StereoToMonoSampleProvider(provider);
        }

        if (provider.WaveFormat.SampleRate != targetFormat.SampleRate)
        {
            provider = new WdlResamplingSampleProvider(provider, targetFormat.SampleRate);
        }

        return provider;
    }

    private static void WriteReader(AudioFileReader reader, WaveFileWriter writer)
    {
        WriteProvider(reader, writer);
    }

    private static void WriteProvider(ISampleProvider provider, WaveFileWriter writer)
    {
        var buffer = new float[provider.WaveFormat.SampleRate * provider.WaveFormat.Channels];
        int read;
        while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
        {
            writer.WriteSamples(buffer, 0, read);
        }
    }
}
