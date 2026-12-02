using System.Runtime.InteropServices;
using System.Windows;
using Windows.Win32;
using VoxKey.Core.Logging;

namespace VoxKey.App.Interop;

/// <summary>
/// Saves and restores the user's clipboard around a paste, and writes the dictated text with
/// the flags that keep it out of Win+V history and the cloud clipboard (spec §6.5 steps 4–7).
/// </summary>
internal sealed class ClipboardGuard
{
    /// <summary>
    /// Formats worth preserving. Anything else (bespoke app formats, delayed rendering) is a
    /// documented casualty of the paste.
    /// </summary>
    private static readonly string[] PreservedFormats =
    [
        DataFormats.UnicodeText,
        DataFormats.Text,
        DataFormats.Html,
        DataFormats.Rtf,
        DataFormats.Dib,
        DataFormats.Bitmap,
        DataFormats.FileDrop,
    ];

    /// <summary>Registered formats that tell the shell not to record this clipboard entry.</summary>
    private const string ExcludeFromMonitors = "ExcludeClipboardContentFromMonitorProcessing";
    private const string CanIncludeInHistory = "CanIncludeInClipboardHistory";
    private const string CanUploadToCloud = "CanUploadToCloudClipboard";

    private const int OpenAttempts = 10;
    private static readonly TimeSpan OpenRetryDelay = TimeSpan.FromMilliseconds(20);

    private readonly IAppLog _log;

    internal ClipboardGuard(IAppLog log) => _log = log;

    /// <summary>
    /// Copies the current clipboard contents out so they can be put back. Returns null when
    /// the clipboard is empty or unreadable, which simply means there is nothing to restore.
    /// </summary>
    internal DataObject? Snapshot()
    {
        DataObject? snapshot = null;

        Try(() =>
        {
            var current = Clipboard.GetDataObject();
            if (current is null)
            {
                return;
            }

            var copy = new DataObject();
            var copied = 0;

            foreach (var format in PreservedFormats)
            {
                if (!current.GetDataPresent(format))
                {
                    continue;
                }

                try
                {
                    var data = current.GetData(format);
                    if (data is not null)
                    {
                        copy.SetData(format, data);
                        copied++;
                    }
                }
                catch (Exception ex) when (ex is COMException or OutOfMemoryException or ExternalException)
                {
                    // One awkward format must not cost us the rest of the snapshot.
                    _log.Warn($"Could not snapshot clipboard format '{format}': {ex.Message}");
                }
            }

            snapshot = copied > 0 ? copy : null;
        }, "read the clipboard");

        return snapshot;
    }

    /// <summary>Puts the dictated text on the clipboard, flagged to stay out of history.</summary>
    internal bool SetText(string text)
    {
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, text);
        data.SetData(ExcludeFromMonitors, new MemoryStream());
        data.SetData(CanIncludeInHistory, Dword(0));
        data.SetData(CanUploadToCloud, Dword(0));

        return Try(() => Clipboard.SetDataObject(data, copy: true), "write to the clipboard");
    }

    /// <summary>
    /// Puts the snapshot back, but only if nothing else wrote to the clipboard in the
    /// meantime — otherwise we would clobber something the user just copied.
    /// </summary>
    internal void Restore(DataObject? snapshot, uint sequenceAfterOurWrite)
    {
        if (snapshot is null)
        {
            return;
        }

        if (SequenceNumber() != sequenceAfterOurWrite)
        {
            _log.Info("Clipboard changed during the paste; leaving the new contents alone.");
            return;
        }

        Try(() => Clipboard.SetDataObject(snapshot, copy: true), "restore the clipboard");
    }

    internal static uint SequenceNumber() => PInvoke.GetClipboardSequenceNumber();

    private static MemoryStream Dword(uint value) => new(BitConverter.GetBytes(value));

    private bool Try(Action action, string what)
    {
        // Another app can hold the clipboard open; the documented cure is to wait and retry.
        for (var attempt = 1; attempt <= OpenAttempts; attempt++)
        {
            try
            {
                action();
                return true;
            }
            catch (COMException) when (attempt < OpenAttempts)
            {
                Thread.Sleep(OpenRetryDelay);
            }
            catch (COMException ex)
            {
                _log.Warn($"Could not {what} after {OpenAttempts} attempts: {ex.Message}");
            }
            catch (ExternalException ex)
            {
                _log.Warn($"Could not {what}: {ex.Message}");
                break;
            }
        }

        return false;
    }
}
