using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace WSR.Services.Audio;

public static class WaveAudioTools
{
    public static double ReadDurationSeconds(string path)
    {
        using var reader = new AudioFileReader(path);
        return Math.Max(0, reader.TotalTime.TotalSeconds);
    }

    public static void MixToWave(IReadOnlyList<string> inputPaths, string outputPath)
    {
        var existingInputs = inputPaths.Where(File.Exists).ToList();
        if (existingInputs.Count == 0)
        {
            throw new InvalidOperationException("No captured audio tracks were available to mix.");
        }

        var readers = new List<AudioFileReader>();
        var temporaryOutputPath = $"{outputPath}.mix-{Guid.NewGuid():N}.tmp";
        try
        {
            foreach (var input in existingInputs)
            {
                readers.Add(new AudioFileReader(input));
            }

            var sampleRate = readers.Max(reader => reader.WaveFormat.SampleRate);
            var providers = readers
                .Select(reader => ToStereoSampleProvider(reader, sampleRate))
                .ToList();
            var mixer = new MixingSampleProvider(providers)
            {
                ReadFully = false
            };

            // Averaging the channels provides deterministic headroom. The clamp
            // is a final guard against malformed source samples outside [-1, 1].
            var protectedMix = new GainAndClampSampleProvider(mixer, 1f / providers.Count);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
            WaveFileWriter.CreateWaveFile16(temporaryOutputPath, protectedMix);
            File.Move(temporaryOutputPath, outputPath, overwrite: true);
        }
        finally
        {
            foreach (var reader in readers)
            {
                reader.Dispose();
            }

            TryDeleteIfExists(temporaryOutputPath);
        }
    }

    public static bool TryRepairWaveHeader(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            if (stream.Length < 12 || stream.Length - 8 > uint.MaxValue)
            {
                return false;
            }

            using var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
            if (!FourCcEquals(reader.ReadBytes(4), "RIFF"))
            {
                return false;
            }

            _ = reader.ReadUInt32();
            if (!FourCcEquals(reader.ReadBytes(4), "WAVE"))
            {
                return false;
            }

            long? dataSizeOffset = null;
            uint declaredDataSize = 0;
            long dataStart = 0;
            ushort blockAlignment = 1;
            while (stream.Position + 8 <= stream.Length)
            {
                var chunkId = reader.ReadBytes(4);
                var chunkSizeOffset = stream.Position;
                var chunkSize = reader.ReadUInt32();
                var chunkDataStart = stream.Position;
                if (FourCcEquals(chunkId, "data"))
                {
                    dataSizeOffset = chunkSizeOffset;
                    declaredDataSize = chunkSize;
                    dataStart = chunkDataStart;
                    break;
                }

                if (FourCcEquals(chunkId, "fmt ") &&
                    chunkSize >= 14 &&
                    chunkDataStart + 14 <= stream.Length)
                {
                    stream.Position = chunkDataStart + 12;
                    blockAlignment = Math.Max((ushort)1, reader.ReadUInt16());
                }

                var nextChunk = chunkDataStart + chunkSize + (chunkSize & 1u);
                if (nextChunk < chunkDataStart || nextChunk > stream.Length)
                {
                    return false;
                }

                stream.Position = nextChunk;
            }

            if (dataSizeOffset is null)
            {
                return false;
            }

            var availableDataBytes = stream.Length - dataStart;
            if (availableDataBytes < 0 || availableDataBytes > uint.MaxValue)
            {
                return false;
            }

            // WaveFileWriter periodically flushes a valid, non-zero data size.
            // A later crash can therefore leave more complete PCM frames at EOF
            // than the last flushed size declares. Expand a terminal data chunk
            // to aligned EOF, while preserving recognized trailing RIFF chunks.
            var hasRecognizedTrailingChunks = declaredDataSize > 0 &&
                                              declaredDataSize < availableDataBytes &&
                                              HasRecognizedTrailingChunks(
                                                  stream,
                                                  dataStart + declaredDataSize + (declaredDataSize & 1u));
            var shouldExpandToEof = declaredDataSize == 0 ||
                                    declaredDataSize > availableDataBytes ||
                                    (declaredDataSize < availableDataBytes && !hasRecognizedTrailingChunks);
            var alignedAvailableDataBytes = availableDataBytes - (availableDataBytes % blockAlignment);
            var repairedDataSize = shouldExpandToEof
                ? (uint)alignedAvailableDataBytes
                : declaredDataSize;

            using var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true);
            stream.Position = 4;
            writer.Write((uint)(stream.Length - 8));
            stream.Position = dataSizeOffset.Value;
            writer.Write(repairedDataSize);
            writer.Flush();
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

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

    private static ISampleProvider ToStereoSampleProvider(AudioFileReader reader, int sampleRate)
    {
        ISampleProvider provider = reader;
        if (provider.WaveFormat.Channels == 1)
        {
            provider = new MonoToStereoSampleProvider(provider);
        }
        else if (provider.WaveFormat.Channels > 2)
        {
            provider = new MultiplexingSampleProvider([provider], 2);
        }

        if (provider.WaveFormat.SampleRate != sampleRate)
        {
            provider = new WdlResamplingSampleProvider(provider, sampleRate);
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

    private static bool FourCcEquals(byte[] value, string expected)
    {
        return value.Length == 4 &&
               value[0] == expected[0] &&
               value[1] == expected[1] &&
               value[2] == expected[2] &&
               value[3] == expected[3];
    }

    private static bool HasRecognizedTrailingChunks(Stream stream, long startOffset)
    {
        if (startOffset == stream.Length)
        {
            return true;
        }

        if (startOffset < 0 || startOffset + 8 > stream.Length)
        {
            return false;
        }

        var originalPosition = stream.Position;
        try
        {
            using var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
            stream.Position = startOffset;
            while (stream.Position + 8 <= stream.Length)
            {
                var chunkId = System.Text.Encoding.ASCII.GetString(reader.ReadBytes(4));
                if (!IsRecognizedTrailingChunk(chunkId))
                {
                    return false;
                }

                var chunkSize = reader.ReadUInt32();
                var chunkDataStart = stream.Position;
                var nextChunk = chunkDataStart + chunkSize + (chunkSize & 1u);
                if (nextChunk < chunkDataStart || nextChunk > stream.Length)
                {
                    return false;
                }

                stream.Position = nextChunk;
            }

            return stream.Position == stream.Length;
        }
        finally
        {
            stream.Position = originalPosition;
        }
    }

    private static bool IsRecognizedTrailingChunk(string chunkId)
    {
        return chunkId is "LIST" or "JUNK" or "PAD " or "fact" or "cue " or
            "smpl" or "bext" or "iXML" or "id3 " or "ID3 " or "PEAK" or "DISP";
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void TryDeleteIfExists(string path)
    {
        try
        {
            DeleteIfExists(path);
        }
        catch
        {
            // Preserve the primary mixing result/error if temporary cleanup fails.
        }
    }

    private sealed class GainAndClampSampleProvider(ISampleProvider source, float gain) : ISampleProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var read = source.Read(buffer, offset, count);
            for (var index = offset; index < offset + read; index++)
            {
                buffer[index] = Math.Clamp(buffer[index] * gain, -1f, 1f);
            }

            return read;
        }
    }
}
