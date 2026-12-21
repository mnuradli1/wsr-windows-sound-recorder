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

    /// <summary>
    /// Combines a Microphone track and a System Audio track into a single stereo
    /// 16-bit PCM WAV where Left = Microphone (Me) and Right = System (Remote).
    /// Keeps RecordingLibrary's 5-file atomic sidecar layout intact while giving
    /// local Whisper deterministic 2-party speaker attribution.
    /// </summary>
    public static void CombineDualChannelToWave(
        string microphonePath,
        string systemPath,
        string outputPath)
    {
        if (!File.Exists(microphonePath) && !File.Exists(systemPath))
        {
            throw new InvalidOperationException("No captured audio tracks were available to combine.");
        }

        if (!File.Exists(microphonePath) || !File.Exists(systemPath))
        {
            MixToWave([microphonePath, systemPath], outputPath);
            return;
        }

        var temporaryOutputPath = $"{outputPath}.dual-{Guid.NewGuid():N}.tmp";
        using var micReader = new AudioFileReader(microphonePath);
        using var sysReader = new AudioFileReader(systemPath);
        try
        {
            var sampleRate = Math.Max(micReader.WaveFormat.SampleRate, sysReader.WaveFormat.SampleRate);
            var targetMono = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
            var micMono = ConvertFormat(micReader, targetMono);
            var sysMono = ConvertFormat(sysReader, targetMono);
            var dualStereo = new DualMonoToStereoSampleProvider(micMono, sysMono);

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
            WaveFileWriter.CreateWaveFile16(temporaryOutputPath, dualStereo);
            File.Move(temporaryOutputPath, outputPath, overwrite: true);
        }
        finally
        {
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

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
        var temporaryOutputPath = $"{outputPath}.concat-{Guid.NewGuid():N}.tmp";
        try
        {
            if (existingInputs.Count == 1)
            {
                File.Copy(existingInputs[0], temporaryOutputPath, overwrite: true);
                File.Move(temporaryOutputPath, outputPath, overwrite: true);
                return;
            }

            using var firstReader = new AudioFileReader(existingInputs[0]);
            var targetChannels = Math.Min(2, Math.Max(1, firstReader.WaveFormat.Channels));
            var targetSampleRate = firstReader.WaveFormat.SampleRate;
            var targetFloatFormat = WaveFormat.CreateIeeeFloatWaveFormat(targetSampleRate, targetChannels);
            var pcm16Format = new WaveFormat(targetSampleRate, 16, targetChannels);

            using (var writer = new WaveFileWriter(temporaryOutputPath, pcm16Format))
            {
                WriteProviderAsPcm16(ConvertFormat(firstReader, targetFloatFormat), writer);

                foreach (var path in existingInputs.Skip(1))
                {
                    using var reader = new AudioFileReader(path);
                    WriteProviderAsPcm16(ConvertFormat(reader, targetFloatFormat), writer);
                }
            }

            File.Move(temporaryOutputPath, outputPath, overwrite: true);
        }
        finally
        {
            TryDeleteIfExists(temporaryOutputPath);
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
        ISampleProvider trimmed = new OffsetSampleProvider(reader)
        {
            Take = TimeSpan.FromSeconds(duration)
        };
        if (trimmed.WaveFormat.Channels > 2)
        {
            trimmed = new DownmixToStereoSampleProvider(trimmed);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
        var temporaryOutputPath = $"{outputPath}.trim-{Guid.NewGuid():N}.tmp";
        try
        {
            WaveFileWriter.CreateWaveFile16(temporaryOutputPath, trimmed);
            File.Move(temporaryOutputPath, outputPath, overwrite: true);
        }
        finally
        {
            TryDeleteIfExists(temporaryOutputPath);
        }
    }

    public static void ApplyVoiceClarityToWave(string inputPath, string outputPath)
    {
        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException("Audio file not found.", inputPath);
        }

        using var reader = new AudioFileReader(inputPath);
        ISampleProvider provider = new VoiceClaritySampleProvider(reader);
        if (provider.WaveFormat.Channels > 2)
        {
            provider = new DownmixToStereoSampleProvider(provider);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
        var temporaryOutputPath = $"{outputPath}.clarity-{Guid.NewGuid():N}.tmp";
        try
        {
            WaveFileWriter.CreateWaveFile16(temporaryOutputPath, provider);
            File.Move(temporaryOutputPath, outputPath, overwrite: true);
        }
        finally
        {
            TryDeleteIfExists(temporaryOutputPath);
        }
    }

    /// <summary>
    /// Non-destructively exports a highlight clip (WAV or M4A/AAC) from the given
    /// time range without modifying the source recording.
    /// </summary>
    public static void ExportClip(
        string inputPath,
        string outputPath,
        double startSeconds,
        double endSeconds,
        bool applyVoiceClarity = false)
    {
        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException("Audio file not found.", inputPath);
        }

        var extension = Path.GetExtension(outputPath);
        if (!extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase))
        {
            if (!applyVoiceClarity)
            {
                TrimToWave(inputPath, outputPath, startSeconds, endSeconds);
                return;
            }

            var tempRaw = $"{outputPath}.clipraw-{Guid.NewGuid():N}.wav";
            try
            {
                TrimToWave(inputPath, tempRaw, startSeconds, endSeconds);
                ApplyVoiceClarityToWave(tempRaw, outputPath);
            }
            finally
            {
                TryDeleteIfExists(tempRaw);
            }

            return;
        }

        var tempWav = $"{outputPath}.clip-{Guid.NewGuid():N}.wav";
        var tempClarityWav = $"{outputPath}.clipc-{Guid.NewGuid():N}.wav";
        var tempM4a = $"{outputPath}.clip-{Guid.NewGuid():N}.m4a";
        try
        {
            TrimToWave(inputPath, tempWav, startSeconds, endSeconds);
            var encodeSource = tempWav;
            if (applyVoiceClarity)
            {
                ApplyVoiceClarityToWave(tempWav, tempClarityWav);
                encodeSource = tempClarityWav;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
            NAudio.MediaFoundation.MediaFoundationApi.Startup();
            using (var reader = new AudioFileReader(encodeSource))
            {
                MediaFoundationEncoder.EncodeToAac(reader, tempM4a, desiredBitRate: 96000);
            }

            File.Move(tempM4a, outputPath, overwrite: true);
        }
        finally
        {
            TryDeleteIfExists(tempWav);
            TryDeleteIfExists(tempClarityWav);
            TryDeleteIfExists(tempM4a);
        }
    }

    private static ISampleProvider ConvertFormat(AudioFileReader reader, WaveFormat targetFormat)
    {
        ISampleProvider provider = reader;
        if (targetFormat.Channels == 1)
        {
            if (provider.WaveFormat.Channels == 2)
            {
                provider = new StereoToMonoSampleProvider(provider);
            }
            else if (provider.WaveFormat.Channels > 2)
            {
                provider = new DownmixToMonoSampleProvider(provider);
            }
        }
        else if (targetFormat.Channels == 2)
        {
            if (provider.WaveFormat.Channels == 1)
            {
                provider = new MonoToStereoSampleProvider(provider);
            }
            else if (provider.WaveFormat.Channels > 2)
            {
                provider = new DownmixToStereoSampleProvider(provider);
            }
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
            provider = new DownmixToStereoSampleProvider(provider);
        }

        if (provider.WaveFormat.SampleRate != sampleRate)
        {
            provider = new WdlResamplingSampleProvider(provider, sampleRate);
        }

        return provider;
    }

    private static void WriteProviderAsPcm16(ISampleProvider provider, WaveFileWriter writer)
    {
        var pcm16Provider = provider.ToWaveProvider16();
        var buffer = new byte[pcm16Provider.WaveFormat.AverageBytesPerSecond];
        int read;
        while ((read = pcm16Provider.Read(buffer, 0, buffer.Length)) > 0)
        {
            writer.Write(buffer, 0, read);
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

    /// <summary>
    /// Downmixes multi-channel (e.g. 5.1 / 7.1) audio to stereo by folding
    /// Center/LFE evenly into L/R and folding surround channels into their
    /// respective sides so speech on the Center channel is never discarded.
    /// </summary>
    private sealed class DownmixToStereoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider source;
        private readonly int sourceChannels;
        private float[] sourceBuffer = [];

        public DownmixToStereoSampleProvider(ISampleProvider source)
        {
            this.source = source;
            sourceChannels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            var framesRequested = count / 2;
            var requiredSourceSamples = checked(framesRequested * sourceChannels);
            if (sourceBuffer.Length < requiredSourceSamples)
            {
                sourceBuffer = new float[requiredSourceSamples];
            }

            var sourceSamplesRead = source.Read(sourceBuffer, 0, requiredSourceSamples);
            var framesRead = sourceSamplesRead / sourceChannels;
            for (var frame = 0; frame < framesRead; frame++)
            {
                var baseIndex = frame * sourceChannels;
                var (left, right) = FoldFrameToStereo(sourceBuffer, baseIndex, sourceChannels);
                buffer[offset + frame * 2] = left;
                buffer[offset + frame * 2 + 1] = right;
            }

            return framesRead * 2;
        }

        internal static (float Left, float Right) FoldFrameToStereo(float[] samples, int offset, int channels)
        {
            if (channels <= 1)
            {
                var mono = Math.Clamp(samples[offset], -1f, 1f);
                return (mono, mono);
            }

            if (channels == 2)
            {
                return (Math.Clamp(samples[offset], -1f, 1f), Math.Clamp(samples[offset + 1], -1f, 1f));
            }

            // Standard SMPTE/WAVE channel order: 0=FL, 1=FR, 2=FC, 3=LFE, 4=BL, 5=BR, 6=SL, 7=SR
            var left = samples[offset];
            var right = samples[offset + 1];
            var leftWeight = 1f;
            var rightWeight = 1f;

            if (channels >= 3)
            {
                var center = samples[offset + 2] * 0.7071f;
                left += center;
                right += center;
                leftWeight += 0.7071f;
                rightWeight += 0.7071f;
            }

            for (var channel = 4; channel < channels; channel++)
            {
                var contribution = samples[offset + channel] * 0.5f;
                if ((channel & 1) == 0)
                {
                    left += contribution;
                    leftWeight += 0.5f;
                }
                else
                {
                    right += contribution;
                    rightWeight += 0.5f;
                }
            }

            return (
                Math.Clamp(left / leftWeight, -1f, 1f),
                Math.Clamp(right / rightWeight, -1f, 1f));
        }
    }

    private sealed class DownmixToMonoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider source;
        private readonly int sourceChannels;
        private float[] sourceBuffer = [];

        public DownmixToMonoSampleProvider(ISampleProvider source)
        {
            this.source = source;
            sourceChannels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            var requiredSourceSamples = checked(count * sourceChannels);
            if (sourceBuffer.Length < requiredSourceSamples)
            {
                sourceBuffer = new float[requiredSourceSamples];
            }

            var sourceSamplesRead = source.Read(sourceBuffer, 0, requiredSourceSamples);
            var framesRead = sourceSamplesRead / sourceChannels;
            for (var frame = 0; frame < framesRead; frame++)
            {
                var baseIndex = frame * sourceChannels;
                var sum = 0f;
                for (var channel = 0; channel < sourceChannels; channel++)
                {
                    sum += sourceBuffer[baseIndex + channel];
                }

                buffer[offset + frame] = Math.Clamp(sum / sourceChannels, -1f, 1f);
            }

            return framesRead;
        }
    }

    private sealed class DualMonoToStereoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider leftSource;
        private readonly ISampleProvider rightSource;
        private float[] leftBuffer = [];
        private float[] rightBuffer = [];

        public DualMonoToStereoSampleProvider(ISampleProvider leftSource, ISampleProvider rightSource)
        {
            this.leftSource = leftSource;
            this.rightSource = rightSource;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(leftSource.WaveFormat.SampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            var framesRequested = count / 2;
            if (framesRequested <= 0)
            {
                return 0;
            }

            if (leftBuffer.Length < framesRequested)
            {
                leftBuffer = new float[framesRequested];
                rightBuffer = new float[framesRequested];
            }

            var leftRead = leftSource.Read(leftBuffer, 0, framesRequested);
            var rightRead = rightSource.Read(rightBuffer, 0, framesRequested);
            var frames = Math.Max(leftRead, rightRead);
            for (var frame = 0; frame < frames; frame++)
            {
                buffer[offset + frame * 2] = frame < leftRead ? Math.Clamp(leftBuffer[frame], -1f, 1f) : 0f;
                buffer[offset + frame * 2 + 1] = frame < rightRead ? Math.Clamp(rightBuffer[frame], -1f, 1f) : 0f;
            }

            return frames * 2;
        }
    }
}
