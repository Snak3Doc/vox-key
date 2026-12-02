using VoxKey.Core.Models;

namespace VoxKey.Core.Asr;

/// <summary>
/// Speech-to-text. Behind an interface so the pipeline can be tested without a GPU, and so a
/// different engine could be dropped in later (spec §12).
/// </summary>
public interface IAsrEngine : IDisposable
{
    ModelStatus Status { get; }

    /// <summary>"cuda" or "cpu". Reported in the Settings footer and the log.</summary>
    string Provider { get; }

    /// <summary>Loads the model. Slow; call on a background thread.</summary>
    void Load();

    /// <summary>16 kHz mono float32 in, punctuated text out. Empty when nothing was heard.</summary>
    string Transcribe(float[] samples16kMono);
}
