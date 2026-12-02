using VoxKey.Core.Audio;

namespace VoxKey.Tests;

public sealed class LevelMeterTests
{
    private static float[] Tone(double amplitude, int count)
    {
        // A constant-magnitude square wave, so RMS == amplitude exactly.
        var samples = new float[count];
        for (var i = 0; i < count; i++)
        {
            samples[i] = (float)(i % 2 == 0 ? amplitude : -amplitude);
        }

        return samples;
    }

    [Fact]
    public void SilenceIsZero()
    {
        Assert.Equal(0, LevelMeter.NormaliseRms(0));
    }

    [Fact]
    public void MinusSixtyDbIsTheFloor()
    {
        Assert.Equal(0, LevelMeter.NormaliseRms(Math.Pow(10, -60.0 / 20.0)), 3);
    }

    [Fact]
    public void MinusSixDbIsTheCeiling()
    {
        Assert.Equal(1, LevelMeter.NormaliseRms(Math.Pow(10, -6.0 / 20.0)), 3);
    }

    [Fact]
    public void FullScaleClampsToOne()
    {
        Assert.Equal(1, LevelMeter.NormaliseRms(1.0));
    }

    [Fact]
    public void BelowTheFloorClampsToZero()
    {
        Assert.Equal(0, LevelMeter.NormaliseRms(Math.Pow(10, -80.0 / 20.0)));
    }

    [Fact]
    public void MinusThirtyThreeDbSitsAboutHalfway()
    {
        Assert.Equal(0.5, LevelMeter.NormaliseRms(Math.Pow(10, -33.0 / 20.0)), 2);
    }

    [Fact]
    public void NoLevelIsProducedUntilAWindowCompletes()
    {
        var meter = new LevelMeter(16_000);

        Assert.False(meter.Add(Tone(0.5, 100)));
        Assert.Equal(0, meter.Level);
    }

    [Fact]
    public void AFullWindowProducesALevel()
    {
        var meter = new LevelMeter(16_000);

        Assert.True(meter.Add(Tone(0.5, 320)));
        Assert.Equal(LevelMeter.NormaliseRms(0.5), meter.Level, 3);
    }

    [Fact]
    public void AttackIsImmediate()
    {
        var meter = new LevelMeter(16_000);
        meter.Add(Tone(0.001, 320));
        var quiet = meter.Level;

        meter.Add(Tone(0.5, 320));

        Assert.True(meter.Level > quiet);
        Assert.Equal(LevelMeter.NormaliseRms(0.5), meter.Level, 3);
    }

    [Fact]
    public void ReleaseDecaysGraduallyRatherThanSnappingToSilence()
    {
        var meter = new LevelMeter(16_000);
        meter.Add(Tone(0.5, 320));
        var loud = meter.Level;

        meter.Add(Tone(0.0, 320));
        var afterOneWindow = meter.Level;

        Assert.True(afterOneWindow < loud);
        Assert.True(afterOneWindow > 0.1, $"expected a gentle release, got {afterOneWindow}");

        // 150 ms is the release time constant, so one of them only takes ~63% off. Half a
        // second of silence (25 windows) should leave the bars visibly down but not dead.
        for (var i = 0; i < 24; i++)
        {
            meter.Add(Tone(0.0, 320));
        }

        Assert.InRange(meter.Level, 0.01, 0.1);

        // A second of silence is effectively zero.
        for (var i = 0; i < 25; i++)
        {
            meter.Add(Tone(0.0, 320));
        }

        Assert.True(meter.Level < 0.01, $"expected near-silence, got {meter.Level}");
    }

    [Fact]
    public void ResetSilencesTheMeter()
    {
        var meter = new LevelMeter(16_000);
        meter.Add(Tone(0.8, 320));

        meter.Reset();

        Assert.Equal(0, meter.Level);
    }

    [Fact]
    public void WindowLengthFollowsTheSampleRate()
    {
        var meter = new LevelMeter(48_000);

        Assert.False(meter.Add(Tone(0.5, 320)));
        Assert.True(meter.Add(Tone(0.5, 640)));
    }
}
