using VoxKey.Core.Models;

namespace VoxKey.Core.Hotkeys;

/// <summary>What the keyboard hook (or a timer) saw.</summary>
public enum HotkeyEventKind
{
    /// <summary>The push-to-talk key went down. Auto-repeat is filtered out by the machine.</summary>
    HotkeyDown,

    HotkeyUp,

    /// <summary>Any other key went down. Used to detect shortcuts.</summary>
    OtherKeyDown,

    /// <summary>The cancel key (Esc) went down.</summary>
    CancelKeyDown,

    /// <summary>A timer pulse, so the machine can act on the hold threshold and the 5-minute cap.</summary>
    Tick,
}

public readonly record struct HotkeyInput(HotkeyEventKind Kind, TimeSpan Timestamp)
{
    public static HotkeyInput Down(TimeSpan at) => new(HotkeyEventKind.HotkeyDown, at);

    public static HotkeyInput Up(TimeSpan at) => new(HotkeyEventKind.HotkeyUp, at);

    public static HotkeyInput OtherKey(TimeSpan at) => new(HotkeyEventKind.OtherKeyDown, at);

    public static HotkeyInput Cancel(TimeSpan at) => new(HotkeyEventKind.CancelKeyDown, at);

    public static HotkeyInput Tick(TimeSpan at) => new(HotkeyEventKind.Tick, at);
}

/// <summary>
/// What the host should do. The machine stays out of audio, cues and overlays; it only says
/// which of these six things just happened.
/// </summary>
public enum HotkeyCommand
{
    None,

    /// <summary>Open the mic and start buffering. No cue and no overlay yet (spec §6.1).</summary>
    BeginArmedCapture,

    /// <summary>It was a tap or a shortcut: close the mic and bin the audio. Silent.</summary>
    DiscardArmed,

    /// <summary>The hold passed the threshold: play the start cue and show the overlay.</summary>
    PromoteToRecording,

    /// <summary>Double-tap: keep the mic open, drop what's buffered, cue and show the locked overlay.</summary>
    BeginHandsFree,

    /// <summary>Stop, play the stop cue and queue the audio for transcription.</summary>
    StopAndSubmit,

    /// <summary>A shortcut key arrived mid-recording: bin the audio with no cue (spec §3.4, §11).</summary>
    DiscardRecording,

    /// <summary>Esc: bin the audio, play the stop cue, hide the overlay.</summary>
    CancelRecording,
}

/// <summary>The machine's answer to one input.</summary>
public readonly record struct HotkeyResponse(
    HotkeyCommand Command,
    RecorderState State,
    RecordingMode Mode = RecordingMode.Hold,
    bool Swallow = false)
{
    public bool HasCommand => Command != HotkeyCommand.None;
}
