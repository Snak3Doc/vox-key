using NAudio.Wave;

namespace VoxKey.Core.Audio;

/// <summary>
/// Averages any number of channels down to one. NAudio ships a stereo-to-mono provider, but
/// some headsets and audio interfaces present four or more capture channels.
/// </summary>
internal sealed class MonoDownmixSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private float[] _scratch = [];

    public MonoDownmixSampleProvider(ISampleProvider source)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(Span<float> buffer)
    {
        if (_channels == 1)
        {
            return _source.Read(buffer);
        }

        var wanted = buffer.Length * _channels;
        if (_scratch.Length < wanted)
        {
            _scratch = new float[wanted];
        }

        var read = _source.Read(_scratch.AsSpan(0, wanted));
        var frames = read / _channels;

        for (var frame = 0; frame < frames; frame++)
        {
            var sum = 0f;
            var baseIndex = frame * _channels;
            for (var channel = 0; channel < _channels; channel++)
            {
                sum += _scratch[baseIndex + channel];
            }

            buffer[frame] = sum / _channels;
        }

        return frames;
    }
}
