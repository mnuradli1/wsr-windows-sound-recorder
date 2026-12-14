using WSR.Core.Models;

namespace WSR.Services.AI;

/// <summary>
/// Energy-gating VAD helper + cross-channel RMS bleed deduplicator for
/// single-file stereo Dual-Channel (L = Me, R = Remote) local Whisper transcription.
/// </summary>
public static class DualChannelTranscriptMerger
{
    public const float DefaultSpeechRmsThreshold = 0.008f;

    /// <summary>
    /// Computes RMS energy of a 16 kHz mono float buffer segment. Returns false
    /// if the channel is effectively silent (preventing Whisper hallucination loops).
    /// </summary>
    public static bool HasSpeechEnergy(ReadOnlySpan<float> samples, float rmsThreshold = DefaultSpeechRmsThreshold)
    {
        return ComputeRms(samples) >= rmsThreshold;
    }

    public static float ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0)
        {
            return 0f;
        }

        double sumSquares = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            var s = samples[i];
            sumSquares += s * s;
        }

        return (float)Math.Sqrt(sumSquares / samples.Length);
    }

    /// <summary>
    /// Merges Me (Left) and Remote (Right) segments chronologically, dropping
    /// acoustic speakerphone bleed duplicates where a Remote utterance bled into
    /// the Mic channel at substantially lower RMS energy during an overlapping window.
    /// </summary>
    public static List<TranscriptSegment> MergeAndDeduplicateBleed(
        IReadOnlyList<TranscriptSegment> meSegments,
        IReadOnlyList<TranscriptSegment> remoteSegments,
        ReadOnlySpan<float> leftSamples16k,
        ReadOnlySpan<float> rightSamples16k,
        int sampleRate = 16_000)
    {
        var keptMe = new List<TranscriptSegment>();
        foreach (var me in meSegments.Where(s => !string.IsNullOrWhiteSpace(s.Text)))
        {
            var isBleed = false;
            foreach (var remote in remoteSegments.Where(s => !string.IsNullOrWhiteSpace(s.Text)))
            {
                if (!OverlapsSignificantly(me, remote))
                {
                    continue;
                }

                if (TextLooksSimilar(me.Text, remote.Text))
                {
                    var leftRms = WindowRms(leftSamples16k, me.StartTime, me.EndTime, sampleRate);
                    var rightRms = WindowRms(rightSamples16k, remote.StartTime, remote.EndTime, sampleRate);
                    // If Remote signal is at least 1.5x stronger than Mic during an identical overlap,
                    // treat the Mic copy as speakerphone acoustic bleed.
                    if (rightRms > leftRms * 1.5f)
                    {
                        isBleed = true;
                        break;
                    }
                }
            }

            if (!isBleed)
            {
                keptMe.Add(me);
            }
        }

        return keptMe
            .Concat(remoteSegments.Where(s => !string.IsNullOrWhiteSpace(s.Text)))
            .OrderBy(s => s.StartTime ?? 0)
            .ThenBy(s => s.EndTime ?? 0)
            .ToList();
    }

    public static string FormatCanonicalTranscript(IReadOnlyList<TranscriptSegment> segments)
    {
        return string.Join(
            "\n\n",
            segments
                .Where(s => !string.IsNullOrWhiteSpace(s.Text))
                .Select(s => $"{s.Speaker}:\n{s.Text.Trim()}"));
    }

    private static bool OverlapsSignificantly(TranscriptSegment a, TranscriptSegment b)
    {
        if (a.StartTime is not { } aStart || b.StartTime is not { } bStart)
        {
            return false;
        }

        var aEnd = a.EndTime ?? (aStart + 2.0);
        var bEnd = b.EndTime ?? (bStart + 2.0);
        var overlap = Math.Min(aEnd, bEnd) - Math.Max(aStart, bStart);
        var minDuration = Math.Max(0.25, Math.Min(aEnd - aStart, bEnd - bStart));
        return overlap >= minDuration * 0.5;
    }

    private static bool TextLooksSimilar(string a, string b)
    {
        var wordsA = Tokenize(a);
        var wordsB = Tokenize(b);
        if (wordsA.Count == 0 || wordsB.Count == 0)
        {
            return false;
        }

        var overlap = wordsA.Intersect(wordsB, StringComparer.OrdinalIgnoreCase).Count();
        var ratio = (double)overlap / Math.Min(wordsA.Count, wordsB.Count);
        return ratio >= 0.6;
    }

    private static HashSet<string> Tokenize(string text)
    {
        return text
            .Split([' ', '\t', '\r', '\n', '.', ',', '!', '?', ':', ';', '"', '\''], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 2)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static float WindowRms(ReadOnlySpan<float> samples, double? startSeconds, double? endSeconds, int sampleRate)
    {
        if (samples.Length == 0 || startSeconds is not { } start)
        {
            return 0f;
        }

        var startIndex = Math.Clamp((int)(start * sampleRate), 0, samples.Length);
        var endIndex = Math.Clamp((int)((endSeconds ?? (start + 1.0)) * sampleRate), startIndex, samples.Length);
        return endIndex > startIndex ? ComputeRms(samples[startIndex..endIndex]) : 0f;
    }
}
