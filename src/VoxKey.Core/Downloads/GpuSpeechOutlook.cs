namespace VoxKey.Core.Downloads;

/// <summary>
/// How worthwhile GPU speech-to-text looks on a given card, used to say something useful to
/// each rather than one message to every card under the VRAM gate (decision 34).
/// </summary>
public enum GpuSpeechOutlook
{
    /// <summary>No CUDA speech runtime exists for this architecture; the setting cannot help.</summary>
    NotPossible,

    /// <summary>Past the VRAM gate, so VoxKey already does this without being asked.</summary>
    Automatic,

    /// <summary>Under the gate with too little projected headroom to be worth trying.</summary>
    Discouraged,

    /// <summary>Under the gate with enough room that it might work, on thin evidence.</summary>
    Uncertain,

    /// <summary>Under the gate, but with more room than any configuration measured working.</summary>
    Promising,
}
