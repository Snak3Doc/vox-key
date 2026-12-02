using System.Diagnostics;
using System.Windows;
using VoxKey.App.Interop;
using VoxKey.Core.Logging;
using VoxKey.Core.Pipeline;

namespace VoxKey.App.Services;

/// <summary>
/// Puts the finished text where the cursor is (spec §6.5).
///
/// Text goes wherever focus is *at paste time*, which is a recorded trade-off: if the user
/// switches windows during "Tidying…", the text lands in the new window. "Copy last
/// transcription" is the recovery path.
/// </summary>
public sealed class PasteService : IPaster
{
    /// <summary>How long to leave our text on the clipboard so the target app can read it.</summary>
    private static readonly TimeSpan ClipboardSettleDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>How long the worker will wait for the UI thread before giving up on a paste.</summary>
    private static readonly TimeSpan UiThreadTimeout = TimeSpan.FromSeconds(3);

    private readonly IAppLog _log;
    private readonly ClipboardGuard _clipboard;

    public PasteService(IAppLog? log = null)
    {
        _log = log ?? NullLog.Instance;
        _clipboard = new ClipboardGuard(_log);
    }

    /// <summary>
    /// Called from the pipeline's worker thread. WPF's clipboard needs an STA thread, so the
    /// work hops to the UI thread and blocks until it is done — the worker is meant to be
    /// busy with exactly this job anyway.
    /// </summary>
    public PasteOutcome Paste(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return PasteOutcome.Failed;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            return PasteOnUiThread(text);
        }

        // Bounded, because the UI thread blocks on this worker during shutdown: an unbounded
        // Invoke would have the two waiting on each other.
        return dispatcher.Invoke(
            () => PasteOnUiThread(text),
            System.Windows.Threading.DispatcherPriority.Send,
            CancellationToken.None,
            UiThreadTimeout);
    }

    private PasteOutcome PasteOnUiThread(string text)
    {

        var window = ForegroundWindowInfo.Current();

        if (ForegroundWindowInfo.IsNonTextWindow(window))
        {
            _log.Info("No text field in focus; leaving the text on the clipboard.");
            return LeaveOnClipboard(text, PasteOutcome.NoTextField);
        }

        if (ForegroundWindowInfo.IsElevatedRelativeToUs(window, _log))
        {
            _log.Info("An elevated window has focus; leaving the text on the clipboard.");
            return LeaveOnClipboard(text, PasteOutcome.AdminWindow);
        }

        var snapshot = _clipboard.Snapshot();

        if (!_clipboard.SetText(text))
        {
            _log.Error("Could not put the text on the clipboard; nothing was pasted.");
            return PasteOutcome.Failed;
        }

        var sequenceAfterOurWrite = ClipboardGuard.SequenceNumber();

        KeyboardInput.ReleaseHeldModifiers();
        if (!KeyboardInput.SendCtrlV())
        {
            _log.Error("SendInput was blocked; the text is still on the clipboard.");
            return PasteOutcome.Failed;
        }

        RestoreAfterDelay(snapshot, sequenceAfterOurWrite);
        return PasteOutcome.Pasted;
    }

    /// <summary>
    /// The no-text-field and admin-window fallbacks deliberately leave the dictation on the
    /// clipboard, so the old contents are not restored (spec §12, clipboard etiquette).
    /// </summary>
    private PasteOutcome LeaveOnClipboard(string text, PasteOutcome outcome) =>
        _clipboard.SetText(text) ? outcome : PasteOutcome.Failed;

    private void RestoreAfterDelay(System.Windows.DataObject? snapshot, uint sequenceAfterOurWrite)
    {
        if (snapshot is null)
        {
            return;
        }

        // Give the target app time to read the clipboard, without blocking the worker.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            Thread.Sleep(ClipboardSettleDelay);
            _clipboard.Restore(snapshot, sequenceAfterOurWrite);
            return;
        }

        var timer = new System.Windows.Threading.DispatcherTimer(
            ClipboardSettleDelay,
            System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => { },
            dispatcher);

        timer.Tick += OnTick;
        timer.Start();

        void OnTick(object? sender, EventArgs e)
        {
            timer.Stop();
            timer.Tick -= OnTick;

            var stopwatch = Stopwatch.StartNew();
            _clipboard.Restore(snapshot, sequenceAfterOurWrite);
            _log.Info($"Clipboard restored in {stopwatch.ElapsedMilliseconds} ms.");
        }
    }
}
