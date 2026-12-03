namespace VoxKey.Core.Audio;

/// <summary>
/// Splits a long recording into pieces the ASR engine can transcribe efficiently.
///
/// Parakeet's cost is not linear in the length of the clip: measured on this project's test
/// machine, a 3 s clip ran at a realtime factor of about 0.06 while a 300 s clip ran at 0.30,
/// so a five-minute dictation took a minute and a half to transcribe. The encoder's attention
/// grows with the square of the sequence length, so a hundred times the audio costs far more
/// than a hundred times the work.
///
/// Cutting the recording into roughly half-minute pieces restores near-linear cost. Cuts land
/// in silence — never mid-word — by looking for the longest quiet stretch near each target
/// boundary, and the transcripts are joined back together afterwards.
/// </summary>
public static class AudioChunker
{
    /// <summary>Recordings at or under this are transcribed whole: the overhead is not worth it.</summary>
    public const double ChunkingThresholdSeconds = 40.0;

    /// <summary>Target length for each piece, chosen from where the realtime factor is still flat.</summary>
    public const double TargetChunkSeconds = 30.0;

    /// <summary>How far back from a target boundary to hunt for a pause.</summary>
    public const double SearchWindowSeconds = 8.0;

    /// <summary>A gap must be at least this long to count as a pause worth cutting at.</summary>
    public const double MinimumPauseMilliseconds = 180.0;

    /// <summary>Never emit a piece shorter than this; it would just cost an extra engine call.</summary>
    public const double MinimumChunkSeconds = 2.0;

    private const double WindowMilliseconds = 20.0;

    /// <summary>
    /// Returns the ranges to transcribe, in order, together covering the whole clip with no
    /// gaps or overlaps. A short clip yields exactly one range.
    /// </summary>
    public static IReadOnlyList<Range> Split(
        ReadOnlySpan<float> samples,
        int sampleRate = AudioCaptureService.TargetSampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);

        if (samples.Length == 0)
        {
            return [];
        }

        if (samples.Length <= (int)(ChunkingThresholdSeconds * sampleRate))
        {
            return [Range.All];
        }

        var windowSamples = Math.Max(1, (int)(sampleRate * WindowMilliseconds / 1000.0));
        var quiet = FindQuietWindows(samples, windowSamples);

        var targetLength = (int)(TargetChunkSeconds * sampleRate);
        var searchLength = (int)(SearchWindowSeconds * sampleRate);
        var minimumLength = (int)(MinimumChunkSeconds * sampleRate);
        var minimumPauseWindows = Math.Max(1, (int)(MinimumPauseMilliseconds / WindowMilliseconds));

        var chunks = new List<Range>();
        var start = 0;

        while (start < samples.Length)
        {
            var remaining = samples.Length - start;

            // Whatever is left fits in one piece, or splitting it would leave a scrap.
            if (remaining <= targetLength + minimumLength)
            {
                chunks.Add(new Range(start, samples.Length));
                break;
            }

            var target = start + targetLength;
            var cut = FindPause(quiet, windowSamples, target, searchLength, minimumPauseWindows)
                      ?? target;

            // Guarantee forward progress even if the search misbehaves.
            cut = Math.Clamp(cut, start + minimumLength, samples.Length);

            chunks.Add(new Range(start, cut));
            start = cut;
        }

        return chunks;
    }

    /// <summary>Marks each 20 ms window as quiet or not, once, so the search is cheap.</summary>
    private static bool[] FindQuietWindows(ReadOnlySpan<float> samples, int windowSamples)
    {
        var threshold = Math.Pow(10.0, SpeechDetector.SpeechThresholdDb / 20.0);
        var count = samples.Length / windowSamples;
        var quiet = new bool[count];

        for (var window = 0; window < count; window++)
        {
            var sumOfSquares = 0.0;
            foreach (var sample in samples.Slice(window * windowSamples, windowSamples))
            {
                sumOfSquares += (double)sample * sample;
            }

            quiet[window] = Math.Sqrt(sumOfSquares / windowSamples) < threshold;
        }

        return quiet;
    }

    /// <summary>
    /// Looks for the longest pause ending at or before <paramref name="target"/>, within
    /// <paramref name="searchLength"/> samples of it, and returns its midpoint. Null when the
    /// speaker simply did not pause.
    /// </summary>
    private static int? FindPause(
        bool[] quiet,
        int windowSamples,
        int target,
        int searchLength,
        int minimumPauseWindows)
    {
        var lastWindow = Math.Min(target / windowSamples, quiet.Length - 1);
        var firstWindow = Math.Max(0, (target - searchLength) / windowSamples);

        var bestStart = -1;
        var bestLength = 0;
        var runStart = -1;

        for (var window = firstWindow; window <= lastWindow; window++)
        {
            if (quiet[window])
            {
                if (runStart < 0)
                {
                    runStart = window;
                }

                var length = window - runStart + 1;
                if (length > bestLength)
                {
                    bestLength = length;
                    bestStart = runStart;
                }
            }
            else
            {
                runStart = -1;
            }
        }

        if (bestLength < minimumPauseWindows)
        {
            return null;
        }

        // Cut in the middle of the pause, so neither side clips a word.
        return (bestStart + (bestLength / 2)) * windowSamples;
    }
}
