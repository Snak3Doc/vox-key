using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using VoxKey.Core.Logging;

namespace VoxKey.Core.Startup;

/// <summary>
/// Keeps one VoxKey per logon session. The first instance owns a named mutex and listens on a
/// named pipe; later instances send "open-settings" down the pipe and exit (spec §3.23).
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string Message = "open-settings";

    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly IAppLog _log;
    private readonly CancellationTokenSource _cts = new();
    private Task? _listener;
    private bool _disposed;

    private SingleInstanceGuard(Mutex mutex, string pipeName, IAppLog log)
    {
        _mutex = mutex;
        _pipeName = pipeName;
        _log = log;
    }

    /// <summary>Raised on a thread-pool thread when another instance asks us to show Settings.</summary>
    public event Action? OpenSettingsRequested;

    /// <summary>
    /// Takes ownership if this is the first instance. Returns false when another instance already
    /// holds it, in which case the caller should <see cref="SignalExistingInstance"/> and exit.
    /// </summary>
    public static bool TryAcquire(string name, IAppLog? log, out SingleInstanceGuard? guard)
    {
        log ??= NullLog.Instance;

        // createdNew (rather than WaitOne) is what makes this work: a mutex is reentrant for the
        // thread that owns it, so WaitOne would hand a second caller in the same process a false
        // win. The kernel object disappears when the last handle closes, so a crashed instance
        // frees the name.
        var mutex = new Mutex(initiallyOwned: false, $@"Local\{name}.mutex", out var createdNew);

        if (!createdNew)
        {
            mutex.Dispose();
            guard = null;
            return false;
        }

        guard = new SingleInstanceGuard(mutex, PipeNameFor(name), log);
        return true;
    }

    /// <summary>Asks the running instance to open Settings. Returns false if nobody answered.</summary>
    public static bool SignalExistingInstance(string name, TimeSpan timeout)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeNameFor(name), PipeDirection.Out);
            client.Connect((int)timeout.TotalMilliseconds);
            var payload = Encoding.UTF8.GetBytes(Message);
            client.Write(payload, 0, payload.Length);
            client.Flush();
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public void StartListening()
    {
        _listener ??= Task.Run(ListenLoopAsync);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();

        // Unblock a server stream that is parked in WaitForConnectionAsync.
        try
        {
            using var poke = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
            poke.Connect(100);
        }
        catch (TimeoutException)
        {
        }
        catch (IOException)
        {
        }

        try
        {
            _listener?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
        }

        // Never acquired, so there is nothing to release: closing the handle frees the name.
        _mutex.Dispose();
        _cts.Dispose();
    }

    private static string PipeNameFor(string name)
    {
        // Scope the pipe to the user so two logged-on users each get their own instance.
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        return $"{name}.{sid}.pipe";
    }

    private async Task ListenLoopAsync()
    {
        var buffer = new byte[64];

        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);

                var read = await server.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(buffer, 0, read);
                if (text.StartsWith(Message, StringComparison.Ordinal))
                {
                    _log.Info("Second instance asked us to open Settings.");
                    OpenSettingsRequested?.Invoke();
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (IOException ex)
            {
                _log.Warn($"Single-instance pipe hiccup: {ex.Message}");
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }
    }
}
