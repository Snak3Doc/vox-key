namespace VoxKey.Core.Pipeline;

/// <summary>Why a paste did not land in a text field.</summary>
public enum PasteOutcome
{
    /// <summary>The text was pasted into the foreground window.</summary>
    Pasted,

    /// <summary>The desktop or taskbar had focus; the text was left on the clipboard.</summary>
    NoTextField,

    /// <summary>An elevated window had focus; the text was left on the clipboard.</summary>
    AdminWindow,

    /// <summary>Something went wrong; the text was left on the clipboard if possible.</summary>
    Failed,
}

/// <summary>
/// The final step of the pipeline, kept behind an interface so the worker can be tested
/// without touching the real clipboard (spec §12).
/// </summary>
public interface IPaster
{
    PasteOutcome Paste(string text);
}
