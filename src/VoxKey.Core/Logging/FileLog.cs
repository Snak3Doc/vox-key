using System.Text;

namespace VoxKey.Core.Logging;

/// <summary>
/// Rolling daily log file under %LocalAppData%\VoxKey\logs, keeping 7 days (spec §5.3).
/// Writes are serialised and best-effort: logging must never take the app down.
/// </summary>
public sealed class FileLog : IAppLog, IDisposable
{
    private const int RetentionDays = 7;

    private readonly string _directory;
    private readonly Lock _gate = new();
    private DateOnly _openDate;
    private StreamWriter? _writer;
    private bool _disposed;

    public FileLog(string? directory = null)
    {
        _directory = directory ?? Path.Combine(AppPaths.LocalData, "logs");
        Directory.CreateDirectory(_directory);
        PruneOldFiles();
    }

    public void Info(string message) => Write("INF", message, null);

    public void Warn(string message) => Write("WRN", message, null);

    public void Error(string message, Exception? exception = null) => Write("ERR", message, exception);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _writer?.Flush();
            _writer?.Dispose();
            _writer = null;
        }
    }

    private void Write(string level, string message, Exception? exception)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                var now = DateTime.Now;
                EnsureWriter(DateOnly.FromDateTime(now));
                if (_writer is null)
                {
                    return;
                }

                var line = new StringBuilder()
                    .Append(now.ToString("HH:mm:ss.fff"))
                    .Append(" [").Append(level).Append("] ")
                    .Append(message);

                if (exception is not null)
                {
                    line.Append(" | ").Append(exception.GetType().Name).Append(": ").Append(exception.Message);
                    if (exception.StackTrace is { Length: > 0 } stack)
                    {
                        line.Append(Environment.NewLine).Append(stack);
                    }
                }

                _writer.WriteLine(line.ToString());
            }
            catch (IOException)
            {
                // A log write must never break dictation.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private void EnsureWriter(DateOnly date)
    {
        if (_writer is not null && _openDate == date)
        {
            return;
        }

        _writer?.Flush();
        _writer?.Dispose();
        _writer = null;

        var path = Path.Combine(_directory, $"voxkey-{date:yyyyMMdd}.log");
        _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            AutoFlush = true,
        };
        _openDate = date;
        PruneOldFiles();
    }

    private void PruneOldFiles()
    {
        try
        {
            var cutoff = DateTime.Now.Date.AddDays(-RetentionDays);
            foreach (var file in Directory.EnumerateFiles(_directory, "voxkey-*.log"))
            {
                var stamp = Path.GetFileNameWithoutExtension(file)["voxkey-".Length..];
                if (DateTime.TryParseExact(stamp, "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var day)
                    && day < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
