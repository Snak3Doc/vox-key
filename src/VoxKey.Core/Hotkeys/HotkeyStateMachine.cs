using VoxKey.Core.Models;
using VoxKey.Core.Settings;

namespace VoxKey.Core.Hotkeys;

/// <summary>
/// The push-to-talk state machine from spec §6.1, with no dependencies on Win32, audio or the
/// UI so it can be driven by synthetic events in tests.
///
/// Timestamps are monotonic and supplied by the caller (the hook's event time, or a timer
/// pulse); the machine never reads the clock itself.
/// </summary>
public sealed class HotkeyStateMachine
{
    /// <summary>
    /// Whether another key arriving during an established recording bins it.
    ///
    /// The spec says both things: §3.4 and the edge-case note in §11 say the recording is
    /// discarded (and that the start cue having played is an accepted glitch), while the
    /// transition list in §6.1 says it keeps recording. Discarding wins here, because the
    /// alternative is that "Right Ctrl + C" quietly pastes a stray dictation afterwards.
    /// </summary>
    public const bool DiscardRecordingOnOtherKey = true;

    private readonly TimeSpan _holdThreshold;
    private readonly TimeSpan _doubleTapWindow;
    private readonly TimeSpan _handsFreeMax;

    private TimeSpan _pressedAt;
    private TimeSpan _handsFreeStartedAt;
    private TimeSpan? _lastTapPressedAt;

    /// <summary>Set when a shortcut key was seen during the current hotkey press.</summary>
    private bool _shortcutInProgress;

    /// <summary>Tracks the physical key so auto-repeat key-downs can be ignored.</summary>
    private bool _hotkeyPhysicallyDown;

    /// <summary>In hands-free, the hotkey is down and may become a stop tap.</summary>
    private bool _handsFreeKeyDown;

    private TimeSpan _handsFreeKeyDownAt;

    public HotkeyStateMachine(HotkeySettings hotkey, TimeSpan handsFreeMax)
    {
        ArgumentNullException.ThrowIfNull(hotkey);
        _holdThreshold = TimeSpan.FromMilliseconds(hotkey.HoldThresholdMs);
        _doubleTapWindow = TimeSpan.FromMilliseconds(hotkey.DoubleTapWindowMs);
        _handsFreeMax = handsFreeMax;
    }

    public RecorderState State { get; private set; } = RecorderState.Idle;

    /// <summary>
    /// True while the host should keep pulsing the machine: for the hold threshold and the
    /// 5-minute cap, but also whenever the hotkey is believed to be held, so a key-up that
    /// never arrives can still be noticed (see <see cref="SyncHotkeyState"/>).
    /// </summary>
    public bool NeedsTicks => State != RecorderState.Idle || _hotkeyPhysicallyDown;

    /// <summary>True when the machine thinks the hotkey is being held down.</summary>
    public bool BelievesHotkeyIsDown => _hotkeyPhysicallyDown;

    public HotkeyResponse Handle(HotkeyInput input) => State switch
    {
        RecorderState.Idle => HandleIdle(input),
        RecorderState.ArmedHold => HandleArmedHold(input),
        RecorderState.Recording => HandleRecording(input),
        RecorderState.HandsFree => HandleHandsFree(input),
        _ => Stay(HotkeyCommand.None),
    };

    /// <summary>
    /// Reconciles the machine with the keyboard's real state, and acts on any difference.
    ///
    /// Key-up events can go missing: Windows does not deliver input to a normal app's
    /// low-level hook while an elevated window has focus, so holding the hotkey, switching to
    /// an admin window and releasing there leaves the machine recording forever, with the
    /// press still counted as held — which then swallows the next press as an auto-repeat.
    /// Polling the real key state and treating a vanished release exactly as a release closes
    /// both gaps, and finishes the dictation rather than losing it.
    /// </summary>
    public HotkeyResponse SyncHotkeyState(bool physicallyDown, TimeSpan timestamp)
    {
        if (physicallyDown || !_hotkeyPhysicallyDown)
        {
            return Stay(HotkeyCommand.None);
        }

        return Handle(HotkeyInput.Up(timestamp));
    }

    /// <summary>Drops everything back to idle, e.g. after the microphone disappears.</summary>    /// <summary>Drops everything back to idle, e.g. after the microphone disappears.</summary>
    public void ForceIdle()
    {
        State = RecorderState.Idle;
        _shortcutInProgress = false;
        _handsFreeKeyDown = false;
        _hotkeyPhysicallyDown = false;
        _lastTapPressedAt = null;
    }

    private HotkeyResponse HandleIdle(HotkeyInput input)
    {
        switch (input.Kind)
        {
            case HotkeyEventKind.HotkeyDown:
                if (_hotkeyPhysicallyDown)
                {
                    // Auto-repeat, or a key-down we already handled.
                    return Stay(HotkeyCommand.None);
                }

                _hotkeyPhysicallyDown = true;
                _pressedAt = input.Timestamp;
                _shortcutInProgress = false;
                return Move(RecorderState.ArmedHold, HotkeyCommand.BeginArmedCapture);

            case HotkeyEventKind.HotkeyUp:
                // The tail of a shortcut, or a release we have already dealt with.
                _hotkeyPhysicallyDown = false;
                return Stay(HotkeyCommand.None);

            default:
                return Stay(HotkeyCommand.None);
        }
    }

    private HotkeyResponse HandleArmedHold(HotkeyInput input)
    {
        switch (input.Kind)
        {
            case HotkeyEventKind.HotkeyDown:
                return Stay(HotkeyCommand.None);

            case HotkeyEventKind.OtherKeyDown:
            case HotkeyEventKind.CancelKeyDown:
                // A shortcut such as Right Ctrl+C. Esc counts too: nothing is "recording" yet,
                // so it must pass through to the focused app untouched.
                _lastTapPressedAt = null;
                return Move(RecorderState.Idle, HotkeyCommand.DiscardArmed);

            case HotkeyEventKind.HotkeyUp:
                _hotkeyPhysicallyDown = false;

                if (input.Timestamp - _pressedAt >= _holdThreshold)
                {
                    // A tick was missed (a busy UI thread, say), but the hold earned a recording
                    // and then ended: treat it as one rather than losing the audio.
                    return Move(RecorderState.Idle, HotkeyCommand.StopAndSubmit, RecordingMode.Hold);
                }

                if (_lastTapPressedAt is { } previous && _pressedAt - previous <= _doubleTapWindow)
                {
                    _lastTapPressedAt = null;
                    _handsFreeStartedAt = input.Timestamp;
                    _handsFreeKeyDown = false;
                    return Move(RecorderState.HandsFree, HotkeyCommand.BeginHandsFree, RecordingMode.HandsFree);
                }

                _lastTapPressedAt = _pressedAt;
                return Move(RecorderState.Idle, HotkeyCommand.DiscardArmed);

            case HotkeyEventKind.Tick:
                if (input.Timestamp - _pressedAt >= _holdThreshold)
                {
                    return Move(RecorderState.Recording, HotkeyCommand.PromoteToRecording);
                }

                return Stay(HotkeyCommand.None);

            default:
                return Stay(HotkeyCommand.None);
        }
    }

    private HotkeyResponse HandleRecording(HotkeyInput input)
    {
        switch (input.Kind)
        {
            case HotkeyEventKind.HotkeyUp:
                _hotkeyPhysicallyDown = false;
                _lastTapPressedAt = null;
                return Move(RecorderState.Idle, HotkeyCommand.StopAndSubmit, RecordingMode.Hold);

            case HotkeyEventKind.CancelKeyDown:
                // Esc is swallowed only while recording (spec §3.5).
                _lastTapPressedAt = null;
                return Move(RecorderState.Idle, HotkeyCommand.CancelRecording, RecordingMode.Hold, swallow: true);

            case HotkeyEventKind.OtherKeyDown when DiscardRecordingOnOtherKey:
                _lastTapPressedAt = null;
                return Move(RecorderState.Idle, HotkeyCommand.DiscardRecording);

            default:
                return Stay(HotkeyCommand.None);
        }
    }

    private HotkeyResponse HandleHandsFree(HotkeyInput input)
    {
        switch (input.Kind)
        {
            case HotkeyEventKind.HotkeyDown:
                if (!_handsFreeKeyDown)
                {
                    _handsFreeKeyDown = true;
                    _hotkeyPhysicallyDown = true;
                    _handsFreeKeyDownAt = input.Timestamp;
                    _shortcutInProgress = false;
                }

                return Stay(HotkeyCommand.None);

            case HotkeyEventKind.OtherKeyDown:
                // Typing while dictating is fine; only a shortcut built on the hotkey matters,
                // and that cancels the pending stop tap rather than stopping the recording.
                if (_handsFreeKeyDown)
                {
                    _shortcutInProgress = true;
                }

                return Stay(HotkeyCommand.None);

            case HotkeyEventKind.HotkeyUp:
                _hotkeyPhysicallyDown = false;
                var wasShortcut = _shortcutInProgress;
                var heldFor = input.Timestamp - _handsFreeKeyDownAt;
                var wasDown = _handsFreeKeyDown;
                _handsFreeKeyDown = false;
                _shortcutInProgress = false;

                if (wasShortcut || !wasDown || heldFor >= _holdThreshold)
                {
                    // Part of a shortcut, or a long hold: spec §6.1 only stops on a tap.
                    return Stay(HotkeyCommand.None);
                }

                return Move(RecorderState.Idle, HotkeyCommand.StopAndSubmit, RecordingMode.HandsFree);

            case HotkeyEventKind.CancelKeyDown:
                _handsFreeKeyDown = false;
                return Move(RecorderState.Idle, HotkeyCommand.CancelRecording, RecordingMode.HandsFree, swallow: true);

            case HotkeyEventKind.Tick:
                if (input.Timestamp - _handsFreeStartedAt >= _handsFreeMax)
                {
                    _handsFreeKeyDown = false;
                    return Move(RecorderState.Idle, HotkeyCommand.StopAndSubmit, RecordingMode.HandsFree);
                }

                return Stay(HotkeyCommand.None);

            default:
                return Stay(HotkeyCommand.None);
        }
    }

    private HotkeyResponse Stay(HotkeyCommand command) => new(command, State);

    private HotkeyResponse Move(RecorderState state, HotkeyCommand command,
        RecordingMode mode = RecordingMode.Hold, bool swallow = false)
    {
        State = state;
        return new HotkeyResponse(command, state, mode, swallow);
    }
}
