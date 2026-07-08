using NAudio.Wave;

namespace WSR.Services.Audio;

public static class WaveformAnalyzer
{
    public static IReadOnlyList<double> ReadPeaks(string audioPath, int bucketCount = 96)
    {
        if (!File.Exists(audioPath) || bucketCount <= 0)
        {
            return [];
        }

        using var reader = new AudioFileReader(audioPath);
        var channels = Math.Max(1, reader.WaveFormat.Channels);
        var totalSamples = Math.Max(1, reader.Length / (reader.WaveFormat.BitsPerSample / 8));
        var samplesPerBucket = Math.Max(channels, (int)(totalSamples / bucketCount));
        var buffer = new float[Math.Max(samplesPerBucket, reader.WaveFormat.SampleRate / 20)];
        var peaks = new List<double>(bucketCount);
        var currentMax = 0f;
        var currentSamples = 0;
        int read;

        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var index = 0; index < read; index++)
            {
                currentMax = Math.Max(currentMax, Math.Abs(buffer[index]));
                currentSamples += 1;
                if (currentSamples < samplesPerBucket)
                {
                    continue;
                }

                peaks.Add(Math.Clamp(currentMax, 0, 1));
                currentMax = 0;
                currentSamples = 0;
            }
        }

        if (currentSamples > 0)
        {
            peaks.Add(Math.Clamp(currentMax, 0, 1));
        }

        if (peaks.Count == 0)
        {
            return [];
        }

        while (peaks.Count < bucketCount)
        {
            peaks.Add(0);
        }

        return peaks.Take(bucketCount).Select(value => Math.Round(value, 3)).ToList();
    }
}
