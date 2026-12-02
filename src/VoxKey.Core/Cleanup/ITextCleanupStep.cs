namespace VoxKey.Core.Cleanup;

/// <summary>
/// One step in the cleanup chain. Keeping the pipeline as a list of these is what lets a new
/// step (history, stats, a different cleaner) be slotted in later (spec §12).
/// </summary>
public interface ITextCleanupStep
{
    /// <summary>Short name for logging. Never logged alongside transcript text.</summary>
    string Name { get; }

    string Apply(string text);
}
