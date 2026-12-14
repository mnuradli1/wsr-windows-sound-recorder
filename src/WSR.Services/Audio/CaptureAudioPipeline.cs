using System.Buffers.Binary;
using NAudio.Wave;

namespace WSR.Services.Audio;

/// <summary>
/// Converts raw WASAPI/WaveIn capture packets (IEEE float 32-bit, PCM 8/16/24/32-bit,
/// arbitrary 1..8+ channels) into compact 16-bit PCM (mono or stereo) while computing
/// the normalized peak level in a single pass.
/// </summary>
public sealed class Pcm16CaptureConverter
{
    private readonly WaveFormat sourceFormat;
    private readonly int bytesPerSourceSample;
    private readonly int sourceChannels;
    private readonly int targetChannels;
    private readonly bool isFloat32;
    private readonly int bitsPerSample;

    public Pcm16CaptureConverter(WaveFormat sourceFormat)
    {
        ArgumentNullException.ThrowIfNull(sourceFormat);
        this.sourceFormat = NormalizeWaveFormat(sourceFormat);
        sourceChannels = Math.Max(1, this.sourceFormat.Channels);
        targetChannels = sourceChannels == 1 ? 1 : 2;
        bitsPerSample = this.sourceFormat.BitsPerSample;
        isFloat32 = this.sourceFormat.Encoding == WaveFormatEncoding.IeeeFloat && bitsPerSample == 32;
        bytesPerSourceSample = Math.Max(1, bitsPerSample / 8);
        OutputFormat = new WaveFormat(this.sourceFormat.SampleRate, 16, targetChannels);
    }

    public WaveFormat OutputFormat { get; }

    public int OutputFrameBytes => targetChannels * sizeof(short);

    public (byte[] Pcm16Bytes, int FrameCount, float PeakLevel) Convert(byte[] sourceBuffer, int bytesRecorded)
    {
        if (bytesRecorded <= 0)
        {
            return ([], 0, 0f);
        }

        var sourceFrameBytes = checked(sourceChannels * bytesPerSourceSample);
        var frameCount = bytesRecorded / sourceFrameBytes;
        if (frameCount <= 0)
        {
            return ([], 0, 0f);
        }

        var output = new byte[checked(frameCount * targetChannels * sizeof(short))];
        var peak = 0f;

        if (!isFloat32 && bitsPerSample == 16 && sourceChannels == targetChannels)
        {
            Buffer.BlockCopy(sourceBuffer, 0, output, 0, output.Length);
            for (var index = 0; index + 1 < output.Length; index += 2)
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(index, 2)) / 32768f;
                peak = Math.Max(peak, Math.Abs(sample));
            }

            return (output, frameCount, Math.Clamp(peak, 0f, 1f));
        }

        var channelScratch = sourceChannels > 2 ? new float[sourceChannels] : null;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var sourceFrameOffset = frame * sourceFrameBytes;
            if (targetChannels == 1)
            {
                var sample = ReadSample(sourceBuffer, sourceFrameOffset);
                peak = Math.Max(peak, Math.Abs(sample));
                WritePcm16(output, frame * 2, sample);
            }
            else if (sourceChannels == 2)
            {
                var left = ReadSample(sourceBuffer, sourceFrameOffset);
                var right = ReadSample(sourceBuffer, sourceFrameOffset + bytesPerSourceSample);
                peak = Math.Max(peak, Math.Max(Math.Abs(left), Math.Abs(right)));
                WritePcm16(output, frame * 4, left);
                WritePcm16(output, frame * 4 + 2, right);
            }
            else
            {
                for (var channel = 0; channel < sourceChannels; channel++)
                {
                    channelScratch![channel] = ReadSample(sourceBuffer, sourceFrameOffset + channel * bytesPerSourceSample);
                }

                var (left, right) = FoldMultiChannelToStereo(channelScratch!, sourceChannels);
                peak = Math.Max(peak, Math.Max(Math.Abs(left), Math.Abs(right)));
                WritePcm16(output, frame * 4, left);
                WritePcm16(output, frame * 4 + 2, right);
            }
        }

        return (output, frameCount, Math.Clamp(peak, 0f, 1f));
    }

    private float ReadSample(byte[] buffer, int offset)
    {
        if (isFloat32)
        {
            var value = BitConverter.ToSingle(buffer, offset);
            return float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0f;
        }

        return bitsPerSample switch
        {
            8 => Math.Clamp((buffer[offset] - 128) / 128f, -1f, 1f),
            16 => Math.Clamp(BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(offset, 2)) / 32768f, -1f, 1f),
            24 => ReadInt24Sample(buffer, offset),
            32 => Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset, 4)) / 2147483648f, -1f, 1f),
            _ => 0f
        };
    }

    private static float ReadInt24Sample(byte[] buffer, int offset)
    {
        var raw = buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16);
        if ((raw & 0x800000) != 0)
        {
            raw |= unchecked((int)0xFF000000);
        }

        return Math.Clamp(raw / 8388608f, -1f, 1f);
    }

    private static void WritePcm16(byte[] destination, int offset, float sample)
    {
        var clamped = Math.Clamp(sample, -1f, 1f);
        var scaled = clamped >= 1f
            ? short.MaxValue
            : clamped <= -1f
                ? short.MinValue
                : (short)Math.Round(clamped * 32767f);
        BinaryPrimitives.WriteInt16LittleEndian(destination.AsSpan(offset, 2), scaled);
    }

    private static (float Left, float Right) FoldMultiChannelToStereo(float[] channels, int count)
    {
        var left = channels[0];
        var right = channels[1];
        var leftWeight = 1f;
        var rightWeight = 1f;

        if (count >= 3)
        {
            var center = channels[2] * 0.7071f;
            left += center;
            right += center;
            leftWeight += 0.7071f;
            rightWeight += 0.7071f;
        }

        for (var index = 4; index < count; index++)
        {
            var contribution = channels[index] * 0.5f;
            if ((index & 1) == 0)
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

    private static WaveFormat NormalizeWaveFormat(WaveFormat format)
    {
        if (format is WaveFormatExtensible extensible)
        {
            try
            {
                return extensible.ToStandardWaveFormat();
            }
            catch
            {
                return format;
            }
        }

        return format;
    }
}

/// <summary>
/// Anchors a WASAPI loopback stream to a monotonic QPC clock so silent intervals
/// (when Windows delivers zero loopback callbacks) are filled with exact silence
/// frames before mixing with a continuous microphone track.
/// </summary>
public sealed class LoopbackSilenceAligner
{
    private readonly int sampleRate;
    private readonly long gapThresholdFrames;
    private readonly long startTimestamp;
    private readonly long timestampFrequency;
    private long framesWritten;

    public LoopbackSilenceAligner(
        int sampleRate,
        long startTimestamp,
        long timestampFrequency,
        double gapThresholdMilliseconds = 25)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        if (timestampFrequency <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timestampFrequency));
        }

        this.sampleRate = sampleRate;
        this.startTimestamp = startTimestamp;
        this.timestampFrequency = timestampFrequency;
        gapThresholdFrames = Math.Max(1, (long)Math.Round(sampleRate * Math.Max(0, gapThresholdMilliseconds) / 1000.0));
    }

    public long FramesWritten => framesWritten;

    /// <summary>
    /// Computes how many silence frames must be prepended before writing an incoming
    /// packet of <paramref name="incomingFrames"/> arriving at <paramref name="nowTimestamp"/>,
    /// and advances the internal frame cursor.
    /// </summary>
    public long ComputeSilencePrefixFrames(long nowTimestamp, int incomingFrames)
    {
        if (incomingFrames <= 0)
        {
            return 0;
        }

        var elapsedTicks = Math.Max(0, nowTimestamp - startTimestamp);
        var expectedTotalFrames = (long)Math.Round((double)elapsedTicks * sampleRate / timestampFrequency);
        var targetFramesBeforePacket = expectedTotalFrames - incomingFrames;
        var missingFrames = targetFramesBeforePacket - framesWritten;
        var silenceFrames = missingFrames >= gapThresholdFrames ? missingFrames : 0;

        framesWritten += silenceFrames + incomingFrames;
        return silenceFrames;
    }

    /// <summary>
    /// Computes trailing silence frames needed at capture stop so a loopback track
    /// that went quiet before stop matches the full capture duration.
    /// </summary>
    public long ComputeTrailingSilenceFrames(long stopTimestamp)
    {
        var elapsedTicks = Math.Max(0, stopTimestamp - startTimestamp);
        var expectedTotalFrames = (long)Math.Round((double)elapsedTicks * sampleRate / timestampFrequency);
        var missingFrames = expectedTotalFrames - framesWritten;
        if (missingFrames < gapThresholdFrames)
        {
            return 0;
        }

        framesWritten += missingFrames;
        return missingFrames;
    }
}
