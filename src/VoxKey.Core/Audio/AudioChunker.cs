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
/// in silence — never mid-word — and the transcripts are joined back together afterwards.
///
/// A cut is only ever made at a genuine pause. If the speaker does not pause near the target
/// boundary the search keeps looking ahead, and if they never pause at all the remainder is
/// transcribed whole, however long that takes. Waiting longer is better than a clipped word:
/// a cut through speech would have Parakeet invent a plausible wrong word on both sides of
/// the join, and a wrong word is worse than a slow one.
/// </summary>
public static class AudioChunker
{
    /// <summary>Recordings at or under this are transcribed whole: the overhead is not worth it.</summary>
    public const double ChunkingThresholdSeconds = 40.0;

    /// <summary>Target length for each piece, chosen from where the realtime factor is still flat.</summary>
    public const double TargetChunkSeconds = 30.0;

    /// <summary>How far back from a target boundary to prefer a pause before looking ahead.</summary>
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
            var earliest = start + minimumLength;
            var cut = FindPause(quiet, windowSamples, target, searchLength, minimumPauseWindows, earliest);

            if (cut is null || cut.Value >= samples.Length)
            {
                // No pause left to cut at: transcribe the rest in one piece rather than
                // slicing through speech.
                chunks.Add(new Range(start, samples.Length));
                break;
            }

            chunks.Add(new Range(start, cut.Value));
            start = cut.Value;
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
    /// Finds where to cut: the longest pause just before <paramref name="target"/> if there is
    /// one, otherwise the first pause after it, however far ahead that is. Null when no pause
    /// remains, which means the rest must be transcribed whole.
    /// </summary>
    private static int? FindPause(
        bool[] quiet,
        int windowSamples,
        int target,
        int searchLength,
        int minimumPauseWindows,
        int earliest)
    {
        var targetWindow = Math.Min(target / windowSamples, quiet.Length - 1);
        var earliestWindow = Math.Max(0, earliest / windowSamples);

        // Prefer a pause shortly before the target, so pieces stay near the target length.
        var backFrom = Math.Max(earliestWindow, (target - searchLength) / windowSamples);
        var best = LongestRun(quiet, backFrom, targetWindow, minimumPauseWindows);
        if (best is not null)
        {
            return Midpoint(best.Value, windowSamples);
        }

        // Otherwise take the next pause whenever it comes. The piece runs long, and that is
        // the intended trade: never cut through speech.
        return FirstRun(quiet, targetWindow + 1, minimumPauseWindows) is { } next
            ? Midpoint(next, windowSamples)
            : null;
    }

    private static int Midpoint((int Start, int Length) run, int windowSamples) =>
        (run.Start + (run.Length / 2)) * windowSamples;

    /// <summary>The longest run of quiet windows in [first, last], if it is long enough.</summary>
    private static (int Start, int Length)? LongestRun(bool[] quiet, int first, int last, int minimumWindows)
    {
        last = Math.Min(last, quiet.Length - 1);

        var bestStart = -1;
        var bestLength = 0;
        var runStart = -1;

        for (var window = Math.Max(0, first); window <= last; window++)
        {
            if (!quiet[window])
            {
                runStart = -1;
                continue;
            }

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

        return bestLength >= minimumWindows ? (bestStart, bestLength) : null;
    }

    /// <summary>The first long-enough run of quiet windows at or after <paramref name="first"/>.</summary>
    private static (int Start, int Length)? FirstRun(bool[] quiet, int first, int minimumWindows)
    {
        var runStart = -1;

        for (var window = Math.Max(0, first); window < quiet.Length; window++)
        {
            if (!quiet[window])
            {
                runStart = -1;
                continue;
            }

            if (runStart < 0)
            {
                runStart = window;
            }

            if (window - runStart + 1 >= minimumWindows)
            {
                // Extend to the full length of this pause so the cut lands in its middle.
                var end = window;
                while (end + 1 < quiet.Length && quiet[end + 1])
                {
                    end++;
                }

                return (runStart, end - runStart + 1);
            }
        }

        return null;
    }
}
