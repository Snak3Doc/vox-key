namespace VoxKey.Core.Models;

/// <summary>
/// One captured utterance waiting to be transcribed. Audio lives in memory only and is
/// released as soon as the job finishes (spec §5.4).
/// </summary>
public sealed class DictationJob
{
    public DictationJob(float[] samples16kMono, DateTime startedUtc, DateTime endedUtc, RecordingMode mode)
    {
        Samples16kMono = samples16kMono;
        StartedUtc = startedUtc;
        EndedUtc = endedUtc;
        Mode = mode;
    }

    public Guid Id { get; } = Guid.NewGuid();

    public float[] Samples16kMono { get; }

    public DateTime StartedUtc { get; }

    public DateTime EndedUtc { get; }

    public RecordingMode Mode { get; }

    public TimeSpan Duration => EndedUtc - StartedUtc;
}
