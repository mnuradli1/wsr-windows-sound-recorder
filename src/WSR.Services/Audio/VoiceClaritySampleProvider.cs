using NAudio.Wave;

namespace WSR.Services.Audio;

/// <summary>
/// Lightweight real-time DSP voice clarity filter combining:
/// 1) 100 Hz 2nd-order Butterworth high-pass filter (removes AC/fan rumble & mic plosives)
/// 2) Gentle 3.2 kHz vocal presence peaking boost (+2.5 dB) for clearer speech intelligibility
/// 3) Smooth RMS soft noise gate attenuating steady background noise below ~-44 dBFS.
/// Zero external native dependencies; safe for both live WASAPI playback and offline WAV pre-processing.
/// </summary>
public sealed class VoiceClaritySampleProvider : ISampleProvider
{
    private readonly ISampleProvider source;
    private readonly int channels;
    private readonly float hpB0, hpB1, hpB2, hpA1, hpA2;
    private readonly float eqB0, eqB1, eqB2, eqA1, eqA2;
    private readonly float[] hpZ1;
    private readonly float[] hpZ2;
    private readonly float[] eqZ1;
    private readonly float[] eqZ2;
    private float envRms;
    private float gateGain = 1f;

    public VoiceClaritySampleProvider(ISampleProvider source)
    {
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        WaveFormat = source.WaveFormat;
        channels = Math.Max(1, WaveFormat.Channels);
        hpZ1 = new float[channels];
        hpZ2 = new float[channels];
        eqZ1 = new float[channels];
        eqZ2 = new float[channels];

        var sampleRate = Math.Max(8000, WaveFormat.SampleRate);
        ComputeHighPass(sampleRate, cutoffHz: 100.0, q: 0.70710678, out hpB0, out hpB1, out hpB2, out hpA1, out hpA2);
        ComputePeakingEq(sampleRate, centerHz: Math.Min(3200.0, sampleRate * 0.42), q: 1.1, gainDb: 2.5, out eqB0, out eqB1, out eqB2, out eqA1, out eqA2);
    }

    public WaveFormat WaveFormat { get; }

    public bool Enabled { get; set; } = true;

    public int Read(float[] buffer, int offset, int count)
    {
        var read = source.Read(buffer, offset, count);
        if (read <= 0 || !Enabled)
        {
            return read;
        }

        const float gateThreshold = 0.0065f; // ~ -44 dBFS
        const float gateFloorGain = 0.12f;   // ~ -18 dB soft attenuation (avoids abrupt dead-air pumping)
        const float envAlpha = 0.004f;
        const float attackAlpha = 0.04f;
        const float releaseAlpha = 0.0015f;

        var frames = read / channels;
        for (var frame = 0; frame < frames; frame++)
        {
            var baseIndex = offset + (frame * channels);
            var frameEnergy = 0f;

            for (var ch = 0; ch < channels; ch++)
            {
                var x = buffer[baseIndex + ch];

                // Stage 1: 100 Hz High-Pass (Direct Form II Transposed)
                var hp = (hpB0 * x) + hpZ1[ch];
                hpZ1[ch] = (hpB1 * x) - (hpA1 * hp) + hpZ2[ch];
                hpZ2[ch] = (hpB2 * x) - (hpA2 * hp);

                // Stage 2: 3.2 kHz Vocal Presence Shelf/Peak
                var y = (eqB0 * hp) + eqZ1[ch];
                eqZ1[ch] = (eqB1 * hp) - (eqA1 * y) + eqZ2[ch];
                eqZ2[ch] = (eqB2 * hp) - (eqA2 * y);

                buffer[baseIndex + ch] = y;
                frameEnergy += y * y;
            }

            var rms = MathF.Sqrt(frameEnergy / channels);
            envRms += envAlpha * (rms - envRms);
            var targetGate = envRms >= gateThreshold ? 1f : gateFloorGain;
            var coeff = targetGate > gateGain ? attackAlpha : releaseAlpha;
            gateGain += coeff * (targetGate - gateGain);

            for (var ch = 0; ch < channels; ch++)
            {
                buffer[baseIndex + ch] = Math.Clamp(buffer[baseIndex + ch] * gateGain, -0.99f, 0.99f);
            }
        }

        return read;
    }

    private static void ComputeHighPass(double fs, double cutoffHz, double q, out float b0, out float b1, out float b2, out float a1, out float a2)
    {
        var w0 = 2.0 * Math.PI * cutoffHz / fs;
        var cosW0 = Math.Cos(w0);
        var alpha = Math.Sin(w0) / (2.0 * q);
        var a0 = 1.0 + alpha;
        b0 = (float)(((1.0 + cosW0) / 2.0) / a0);
        b1 = (float)(-(1.0 + cosW0) / a0);
        b2 = (float)(((1.0 + cosW0) / 2.0) / a0);
        a1 = (float)((-2.0 * cosW0) / a0);
        a2 = (float)((1.0 - alpha) / a0);
    }

    private static void ComputePeakingEq(double fs, double centerHz, double q, double gainDb, out float b0, out float b1, out float b2, out float a1, out float a2)
    {
        var a = Math.Pow(10.0, gainDb / 40.0);
        var w0 = 2.0 * Math.PI * centerHz / fs;
        var cosW0 = Math.Cos(w0);
        var alpha = Math.Sin(w0) / (2.0 * q);
        var a0 = 1.0 + (alpha / a);
        b0 = (float)((1.0 + (alpha * a)) / a0);
        b1 = (float)((-2.0 * cosW0) / a0);
        b2 = (float)((1.0 - (alpha * a)) / a0);
        a1 = (float)((-2.0 * cosW0) / a0);
        a2 = (float)((1.0 - (alpha / a)) / a0);
    }
}
