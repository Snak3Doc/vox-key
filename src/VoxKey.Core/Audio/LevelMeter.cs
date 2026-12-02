namespace VoxKey.Core.Audio;

/// <summary>
/// Turns raw samples into the 0–1 number the overlay bars and the Settings meter draw.
/// RMS over ~20 ms windows, converted to dBFS, mapped −60 dB → 0 and −6 dB → 1, with an
/// instant attack and a ~150 ms release so the bars rise sharply and fall smoothly (spec §6.6).
/// </summary>
public sealed class LevelMeter
{
    public const double FloorDb = -60.0;
    public const double CeilingDb = -6.0;
    public const double WindowMilliseconds = 20.0;
    public const double ReleaseMilliseconds = 150.0;

    private readonly int _windowSamples;
    private double _sumOfSquares;
    private int _windowFill;

    public LevelMeter(int sampleRate = 16_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        _windowSamples = Math.Max(1, (int)(sampleRate * WindowMilliseconds / 1000.0));
    }

    /// <summary>Smoothed level, 0–1.</summary>
    public double Level { get; private set; }

    /// <summary>
    /// Feeds samples in. Returns true when at least one 20 ms window completed, i.e. when
    /// <see cref="Level"/> is worth reading again.
    /// </summary>
    public bool Add(ReadOnlySpan<float> samples)
    {
        var produced = false;

        foreach (var sample in samples)
        {
            _sumOfSquares += (double)sample * sample;
            if (++_windowFill < _windowSamples)
            {
                continue;
            }

            Push(NormaliseRms(Math.Sqrt(_sumOfSquares / _windowSamples)));
            _sumOfSquares = 0;
            _windowFill = 0;
            produced = true;
        }

        return produced;
    }

    /// <summary>Drops to silence immediately. Called when capture stops.</summary>
    public void Reset()
    {
        Level = 0;
        _sumOfSquares = 0;
        _windowFill = 0;
    }

    /// <summary>Maps an RMS amplitude (0–1) onto the meter's 0–1 range.</summary>
    public static double NormaliseRms(double rms)
    {
        if (rms <= 0)
        {
            return 0;
        }

        var db = 20.0 * Math.Log10(rms);
        return Math.Clamp((db - FloorDb) / (CeilingDb - FloorDb), 0.0, 1.0);
    }

    private void Push(double target)
    {
        if (target >= Level)
        {
            // Fast attack: a sudden sound should move the bars on the very next frame.
            Level = target;
            return;
        }

        var decay = Math.Exp(-WindowMilliseconds / ReleaseMilliseconds);
        Level = target + ((Level - target) * decay);
    }
}
