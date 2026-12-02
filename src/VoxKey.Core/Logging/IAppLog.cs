namespace VoxKey.Core.Logging;

/// <summary>
/// Minimal logging surface. Implementations must never be handed transcript text or audio
/// (spec §5.3).
/// </summary>
public interface IAppLog
{
    void Info(string message);

    void Warn(string message);

    void Error(string message, Exception? exception = null);
}

/// <summary>Drops everything. Used by tests and by code paths before logging is configured.</summary>
public sealed class NullLog : IAppLog
{
    public static readonly NullLog Instance = new();

    public void Info(string message)
    {
    }

    public void Warn(string message)
    {
    }

    public void Error(string message, Exception? exception = null)
    {
    }
}
