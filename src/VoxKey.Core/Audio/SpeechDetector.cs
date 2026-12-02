namespace VoxKey.Core.Audio;

/// <summary>
/// Decides whether a recording contains any speech at all, before it reaches the ASR engine.
///
/// Parakeet returns an empty string for a second or more of silence, but on very short silent
/// clips it emits a high-prior backchannel word instead — "Okay.", "Yeah.", "Mm-hmm.", "True."
/// Tapping the hotkey just past the hold threshold and saying nothing would therefore paste a
/// word the user never said. Rule-based cleanup cannot help: §6.3 deliberately keeps "okay"
/// and "yeah" because they carry meaning, and the LLM pass is skipped under four words.
///
/// So silence is caught here instead, which also saves the ASR call.
/// </summary>
public static class SpeechDetector
{
    /// <summary>
    /// A 20 ms window louder than this counts towards speech. Measured room noise on this
    /// project's test machine sat between −61 and −75 dBFS, and speech at a normal distance
    /// reaches −40 to −20 dBFS, so this sits in the gap with margin on both sides.
    /// </summary>
    public const double SpeechThresholdDb = -50.0;

    /// <summary>
    /// How much loud-enough audio a clip needs before it is worth transcribing. A keyboard
    /// click or the app's own start cue is one or two windows; even a single short word is
    /// well over 100 ms, so this separates them.
    /// </summary>
    public const double MinimumSpeechMilliseconds = 100.0;

    private const double WindowMilliseconds = 20.0;

    /// <summary>True when the clip holds at least <see cref="MinimumSpeechMilliseconds"/> of audio above the threshold.</summary>
    public static bool ContainsSpeech(ReadOnlySpan<float> samples, int sampleRate = AudioCaptureService.TargetSampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);

        var windowSamples = Math.Max(1, (int)(sampleRate * WindowMilliseconds / 1000.0));
        var windowsNeeded = (int)Math.Ceiling(MinimumSpeechMilliseconds / WindowMilliseconds);
        var threshold = Math.Pow(10.0, SpeechThresholdDb / 20.0);

        var loudWindows = 0;

        for (var start = 0; start + windowSamples <= samples.Length; start += windowSamples)
        {
            var sumOfSquares = 0.0;
            foreach (var sample in samples.Slice(start, windowSamples))
            {
                sumOfSquares += (double)sample * sample;
            }

            if (Math.Sqrt(sumOfSquares / windowSamples) < threshold)
            {
                continue;
            }

            // Windows need not be contiguous: speech has gaps between syllables.
            if (++loudWindows >= windowsNeeded)
            {
                return true;
            }
        }

        return false;
    }
}
