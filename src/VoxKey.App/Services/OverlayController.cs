using System.Windows.Threading;
using VoxKey.App.Views;
using VoxKey.Core.Models;

namespace VoxKey.App.Services;

/// <summary>
/// Decides what the overlay shows. Recording always wins visually; a transient message beats
/// "Tidying…"; "Tidying…" shows while jobs are in flight (spec §6.2, §9.1).
/// All members must be called on the UI thread.
/// </summary>
public sealed class OverlayController : IDisposable
{
    private static readonly TimeSpan NothingHeardDuration = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan NoticeDuration = TimeSpan.FromSeconds(2.5);

    private readonly OverlayWindow _window = new();
    private readonly DispatcherTimer _flashTimer;

    private RecordingMode? _recording;
    private int _queuedJobs;
    private OverlayState _flashState = OverlayState.Hidden;
    private string? _flashText;

    public OverlayController()
    {
        _flashTimer = new DispatcherTimer();
        _flashTimer.Tick += (_, _) =>
        {
            _flashTimer.Stop();
            _flashState = OverlayState.Hidden;
            _flashText = null;
            Refresh();
        };
    }

    /// <summary>What the overlay is showing right now. Exposed for tests and logging.</summary>
    public OverlayState Current => _window.State;

    public void BeginRecording(RecordingMode mode)
    {
        _recording = mode;
        ClearFlash();
        Refresh();
    }

    public void EndRecording()
    {
        _recording = null;
        Refresh();
    }

    /// <summary>Number of jobs queued or in flight; drives the "Tidying…" state.</summary>
    public void SetQueuedJobs(int count)
    {
        _queuedJobs = Math.Max(0, count);
        Refresh();
    }

    public void SetLevel(double level) => _window.SetLevel(level);

    /// <summary>Shows a short message, then falls back to whatever should be on screen.</summary>
    public void Flash(OverlayState state, string? text = null)
    {
        _flashState = state;
        _flashText = text;

        _flashTimer.Stop();
        _flashTimer.Interval = state == OverlayState.NothingHeard ? NothingHeardDuration : NoticeDuration;
        _flashTimer.Start();

        Refresh();
    }

    /// <summary>Hides everything immediately, e.g. after Esc with nothing queued.</summary>
    public void Reset()
    {
        _recording = null;
        ClearFlash();
        Refresh();
    }

    public void Dispose()
    {
        _flashTimer.Stop();
        _window.Close();
    }

    private void ClearFlash()
    {
        _flashTimer.Stop();
        _flashState = OverlayState.Hidden;
        _flashText = null;
    }

    private void Refresh()
    {
        if (_recording is { } mode)
        {
            _window.ShowState(mode == RecordingMode.HandsFree ? OverlayState.HandsFree : OverlayState.Recording);
            return;
        }

        if (_flashState != OverlayState.Hidden)
        {
            _window.ShowState(_flashState, _flashText);
            return;
        }

        if (_queuedJobs > 0)
        {
            _window.ShowState(OverlayState.Processing);
            return;
        }

        _window.HidePill();
    }
}
