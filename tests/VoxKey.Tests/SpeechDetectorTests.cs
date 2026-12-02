using VoxKey.Core.Audio;

namespace VoxKey.Tests;

public sealed class SpeechDetectorTests
{
    private const int Rate = 16_000;

    /// <summary>Constant-magnitude samples, so RMS equals the amplitude exactly.</summary>
    private static float[] Level(double amplitude, double milliseconds)
    {
        var samples = new float[(int)(Rate * milliseconds / 1000.0)];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(i % 2 == 0 ? amplitude : -amplitude);
        }

        return samples;
    }

    private static float[] Concat(params float[][] parts) => [.. parts.SelectMany(p => p)];

    private static double Db(double db) => Math.Pow(10, db / 20.0);

    [Fact]
    public void PureSilenceIsNotSpeech()
    {
        Assert.False(SpeechDetector.ContainsSpeech(new float[Rate]));
    }

    [Fact]
    public void RoomNoiseIsNotSpeech()
    {
        // Measured on the test machine: about -61 dBFS with the mic open and nobody talking.
        Assert.False(SpeechDetector.ContainsSpeech(Level(Db(-61), 1000)));
    }

    [Fact]
    public void AQuietRoomAtMinusFiftyFiveIsNotSpeech()
    {
        Assert.False(SpeechDetector.ContainsSpeech(Level(Db(-55), 1000)));
    }

    [Fact]
    public void NormalSpeechIsDetected()
    {
        Assert.True(SpeechDetector.ContainsSpeech(Level(Db(-30), 300)));
    }

    [Fact]
    public void QuietSpeechIsStillDetected()
    {
        Assert.True(SpeechDetector.ContainsSpeech(Level(Db(-45), 300)));
    }

    [Fact]
    public void AShortClickIsNotSpeech()
    {
        // The app's own start cue is ~18 ms at about -19 dBFS, and a keyboard tap is similar.
        var clip = Concat(Level(Db(-19), 20), Level(Db(-65), 500));

        Assert.False(SpeechDetector.ContainsSpeech(clip));
    }

    [Fact]
    public void TwoClicksAreStillNotSpeech()
    {
        var clip = Concat(
            Level(Db(-19), 20), Level(Db(-65), 200),
            Level(Db(-19), 20), Level(Db(-65), 200));

        Assert.False(SpeechDetector.ContainsSpeech(clip));
    }

    [Fact]
    public void JustUnderTheMinimumIsNotSpeech()
    {
        Assert.False(SpeechDetector.ContainsSpeech(Level(Db(-30), 80)));
    }

    [Fact]
    public void JustOverTheMinimumIsSpeech()
    {
        Assert.True(SpeechDetector.ContainsSpeech(Level(Db(-30), 120)));
    }

    [Fact]
    public void SpeechBrokenBySyllableGapsStillCounts()
    {
        // Loud windows need not be contiguous.
        var clip = Concat(
            Level(Db(-30), 40), Level(Db(-70), 60),
            Level(Db(-30), 40), Level(Db(-70), 60),
            Level(Db(-30), 40));

        Assert.True(SpeechDetector.ContainsSpeech(clip));
    }

    [Fact]
    public void AShortTapOfTheHotkeyWithNoSpeechIsRejected()
    {
        // The reported bug: ~400 ms of near-silence made Parakeet emit "Okay." or "Yeah."
        Assert.False(SpeechDetector.ContainsSpeech(Level(Db(-62), 400)));
    }

    [Fact]
    public void AnEmptyClipIsNotSpeech()
    {
        Assert.False(SpeechDetector.ContainsSpeech([]));
    }

    [Fact]
    public void AClipShorterThanOneWindowIsNotSpeech()
    {
        Assert.False(SpeechDetector.ContainsSpeech(Level(Db(-20), 10)));
    }
}
