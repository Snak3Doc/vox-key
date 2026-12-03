using VoxKey.Core.Audio;

namespace VoxKey.Tests;

public sealed class AudioChunkerTests
{
    private const int Rate = 16_000;

    private static float[] Loud(double seconds) => Fill(seconds, 0.2);

    private static float[] Quiet(double seconds) => Fill(seconds, 0.0001);

    private static float[] Fill(double seconds, double amplitude)
    {
        var samples = new float[(int)(Rate * seconds)];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(i % 2 == 0 ? amplitude : -amplitude);
        }

        return samples;
    }

    private static float[] Concat(params float[][] parts) => [.. parts.SelectMany(p => p)];

    private static (int Offset, int Length) Resolve(Range range, int total) => range.GetOffsetAndLength(total);

    /// <summary>Every chunk in order, covering the clip exactly once.</summary>
    private static void AssertCoversExactly(IReadOnlyList<Range> chunks, int total)
    {
        var position = 0;
        foreach (var chunk in chunks)
        {
            var (offset, length) = Resolve(chunk, total);
            Assert.Equal(position, offset);
            Assert.True(length > 0, "a chunk was empty");
            position += length;
        }

        Assert.Equal(total, position);
    }

    [Fact]
    public void EmptyAudioGivesNoChunks()
    {
        Assert.Empty(AudioChunker.Split([]));
    }

    [Fact]
    public void AShortRecordingIsOneChunk()
    {
        var audio = Loud(5);

        var chunks = AudioChunker.Split(audio);

        Assert.Single(chunks);
        Assert.Equal((0, audio.Length), Resolve(chunks[0], audio.Length));
    }

    [Fact]
    public void ARecordingAtTheThresholdIsStillOneChunk()
    {
        Assert.Single(AudioChunker.Split(Loud(AudioChunker.ChunkingThresholdSeconds)));
    }

    [Fact]
    public void ALongRecordingIsSplit()
    {
        var audio = Loud(300);

        var chunks = AudioChunker.Split(audio);

        Assert.True(chunks.Count > 1, "a five-minute clip should be split");
        AssertCoversExactly(chunks, audio.Length);
    }

    [Fact]
    public void TheCutLandsInThePause()
    {
        // Speech, a clear pause at 30 s, then more speech.
        var audio = Concat(Loud(30), Quiet(1), Loud(30));

        var chunks = AudioChunker.Split(audio);
        var (_, firstLength) = Resolve(chunks[0], audio.Length);

        // The cut should sit inside the quiet second, not in either speech run.
        Assert.InRange(firstLength / (double)Rate, 30.0, 31.0);
        AssertCoversExactly(chunks, audio.Length);
    }

    [Fact]
    public void APauseBeforeTheTargetIsPreferredOverCuttingMidWord()
    {
        // The only pause is at 25 s, four seconds before the 30 s target.
        var audio = Concat(Loud(25), Quiet(0.5), Loud(40));

        var chunks = AudioChunker.Split(audio);
        var (_, firstLength) = Resolve(chunks[0], audio.Length);

        Assert.InRange(firstLength / (double)Rate, 25.0, 25.6);
    }

    [Fact]
    public void ContinuousSpeechIsStillSplitSoItCannotRunAway()
    {
        // No pause anywhere: a forced cut is better than quadratic transcription cost.
        var audio = Loud(200);

        var chunks = AudioChunker.Split(audio);

        Assert.True(chunks.Count > 1);
        AssertCoversExactly(chunks, audio.Length);
    }

    [Fact]
    public void NoChunkIsAbsurdlyLong()
    {
        var audio = Loud(300);

        foreach (var chunk in AudioChunker.Split(audio))
        {
            var (_, length) = Resolve(chunk, audio.Length);
            var seconds = length / (double)Rate;

            // Target plus the leftover allowance, with room for the pause search.
            Assert.True(seconds <= AudioChunker.TargetChunkSeconds + AudioChunker.MinimumChunkSeconds + 1,
                $"chunk of {seconds:0.0}s is too long");
        }
    }

    [Fact]
    public void NoChunkIsATinyScrap()
    {
        var audio = Concat(Loud(300), Quiet(0.3));

        foreach (var chunk in AudioChunker.Split(audio))
        {
            var (_, length) = Resolve(chunk, audio.Length);
            Assert.True(length / (double)Rate >= AudioChunker.MinimumChunkSeconds,
                "a chunk was shorter than the minimum");
        }
    }

    [Fact]
    public void SilenceThroughoutStillCoversTheClip()
    {
        var audio = Quiet(120);

        AssertCoversExactly(AudioChunker.Split(audio), audio.Length);
    }

    [Fact]
    public void AFiveMinuteRecordingSplitsIntoRoughlyHalfMinutePieces()
    {
        var audio = Loud(300);

        var chunks = AudioChunker.Split(audio);

        // 300 s at a 30 s target: about ten pieces, give or take the leftover rule.
        Assert.InRange(chunks.Count, 8, 12);
    }
}
