using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace VoxKey.Core.Models;

/// <summary>
/// Observable snapshot of what the app is doing, shared by the tray, the overlay and Settings.
/// All mutation happens on the UI thread.
/// </summary>
public sealed class AppState : INotifyPropertyChanged
{
    private RecorderState _recorder = RecorderState.Idle;
    private int _queuedJobs;
    private ModelStatus _parakeet = ModelStatus.NotInstalled;
    private ModelStatus _llm = ModelStatus.NotInstalled;
    private bool _parakeetOnGpu;
    private string? _lastFinalText;
    private string? _statusNote;

    public event PropertyChangedEventHandler? PropertyChanged;

    public RecorderState Recorder
    {
        get => _recorder;
        set => Set(ref _recorder, value);
    }

    /// <summary>Jobs queued or in flight, including the one being processed.</summary>
    public int QueuedJobs
    {
        get => _queuedJobs;
        set => Set(ref _queuedJobs, value);
    }

    public ModelStatus Parakeet
    {
        get => _parakeet;
        set => Set(ref _parakeet, value);
    }

    public ModelStatus Llm
    {
        get => _llm;
        set => Set(ref _llm, value);
    }

    /// <summary>
    /// Whether the speech model really ended up in VRAM. Verified by a VRAM delta rather than
    /// by the provider name, because sherpa-onnx's CPU build accepts provider="cuda" and
    /// quietly falls back. Surfaced in Settings so a GPU attempt that did not take is visible
    /// without opening the log.
    /// </summary>
    public bool ParakeetOnGpu
    {
        get => _parakeetOnGpu;
        set => Set(ref _parakeetOnGpu, value);
    }

    /// <summary>Most recent pasted text. Memory only, cleared on exit (spec §5.4).</summary>
    public string? LastFinalText
    {
        get => _lastFinalText;
        set => Set(ref _lastFinalText, value);
    }

    /// <summary>Extra line for the tray status, e.g. "Using default mic (saved mic not found)".</summary>
    public string? StatusNote
    {
        get => _statusNote;
        set => Set(ref _statusNote, value);
    }

    public bool IsRecording => Recorder is RecorderState.Recording or RecorderState.HandsFree;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        if (name is nameof(Recorder))
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRecording)));
        }
    }
}
