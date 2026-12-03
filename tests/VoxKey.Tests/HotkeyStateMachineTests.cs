using VoxKey.Core.Hotkeys;
using VoxKey.Core.Models;
using VoxKey.Core.Settings;

namespace VoxKey.Tests;

/// <summary>
/// Drives the state machine with synthetic timestamps, covering every transition in spec §6.1.
/// </summary>
public sealed class HotkeyStateMachineTests
{
    private static TimeSpan Ms(double value) => TimeSpan.FromMilliseconds(value);

    private static HotkeyStateMachine New(int hold = 250, int doubleTap = 350, int handsFreeSeconds = 300) =>
        new(new HotkeySettings { HoldThresholdMs = hold, DoubleTapWindowMs = doubleTap },
            TimeSpan.FromSeconds(handsFreeSeconds));

    /// <summary>Presses and holds past the threshold, leaving the machine in Recording.</summary>
    private static HotkeyStateMachine Recording(out TimeSpan now, int hold = 250)
    {
        var machine = New(hold);
        machine.Handle(HotkeyInput.Down(Ms(0)));
        machine.Handle(HotkeyInput.Tick(Ms(hold)));
        Assert.Equal(RecorderState.Recording, machine.State);
        now = Ms(hold);
        return machine;
    }

    /// <summary>Double-taps into hands-free. Returns the machine at t = 400 ms.</summary>
    private static HotkeyStateMachine HandsFree(out TimeSpan now)
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));
        machine.Handle(HotkeyInput.Up(Ms(80)));
        machine.Handle(HotkeyInput.Down(Ms(200)));
        var response = machine.Handle(HotkeyInput.Up(Ms(260)));
        Assert.Equal(HotkeyCommand.BeginHandsFree, response.Command);
        Assert.Equal(RecorderState.HandsFree, machine.State);
        now = Ms(400);
        return machine;
    }

    // ---------------- Idle ----------------

    [Fact]
    public void PressingTheHotkeyArmsAndOpensTheMicImmediately()
    {
        var machine = New();

        var response = machine.Handle(HotkeyInput.Down(Ms(0)));

        Assert.Equal(HotkeyCommand.BeginArmedCapture, response.Command);
        Assert.Equal(RecorderState.ArmedHold, machine.State);
        Assert.False(response.Swallow);
    }

    [Fact]
    public void AutoRepeatKeyDownsAreIgnored()
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));

        var repeat = machine.Handle(HotkeyInput.Down(Ms(40)));

        Assert.Equal(HotkeyCommand.None, repeat.Command);
        Assert.Equal(RecorderState.ArmedHold, machine.State);
    }

    [Fact]
    public void EscapeWhileIdlePassesThroughUntouched()
    {
        var machine = New();

        var response = machine.Handle(HotkeyInput.Cancel(Ms(0)));

        Assert.Equal(HotkeyCommand.None, response.Command);
        Assert.False(response.Swallow);
        Assert.Equal(RecorderState.Idle, machine.State);
    }

    [Fact]
    public void OtherKeysWhileIdleDoNothing()
    {
        var machine = New();

        Assert.Equal(HotkeyCommand.None, machine.Handle(HotkeyInput.OtherKey(Ms(0))).Command);
    }

    // ---------------- ArmedHold ----------------

    [Fact]
    public void AShortcutDuringTheArmedWindowBinsTheAudioSilently()
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));

        var response = machine.Handle(HotkeyInput.OtherKey(Ms(100)));

        Assert.Equal(HotkeyCommand.DiscardArmed, response.Command);
        Assert.Equal(RecorderState.Idle, machine.State);
        Assert.False(response.Swallow);
    }

    [Fact]
    public void EscapeDuringTheArmedWindowIsAShortcutAndIsNotSwallowed()
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));

        var response = machine.Handle(HotkeyInput.Cancel(Ms(100)));

        Assert.Equal(HotkeyCommand.DiscardArmed, response.Command);
        Assert.False(response.Swallow);
    }

    [Fact]
    public void ReleasingTheHotkeyAfterAShortcutDoesNothingMore()
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));
        machine.Handle(HotkeyInput.OtherKey(Ms(100)));

        var response = machine.Handle(HotkeyInput.Up(Ms(400)));

        Assert.Equal(HotkeyCommand.None, response.Command);
        Assert.Equal(RecorderState.Idle, machine.State);
    }

    [Fact]
    public void AShortKeyPressIsATapAndIsDiscarded()
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));

        var response = machine.Handle(HotkeyInput.Up(Ms(120)));

        Assert.Equal(HotkeyCommand.DiscardArmed, response.Command);
        Assert.Equal(RecorderState.Idle, machine.State);
    }

    [Fact]
    public void TicksBeforeTheThresholdChangeNothing()
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));

        Assert.Equal(HotkeyCommand.None, machine.Handle(HotkeyInput.Tick(Ms(249))).Command);
        Assert.Equal(RecorderState.ArmedHold, machine.State);
    }

    [Fact]
    public void ReachingTheHoldThresholdStartsRecording()
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));

        var response = machine.Handle(HotkeyInput.Tick(Ms(250)));

        Assert.Equal(HotkeyCommand.PromoteToRecording, response.Command);
        Assert.Equal(RecorderState.Recording, machine.State);
    }

    [Fact]
    public void TheHoldThresholdComesFromSettings()
    {
        var machine = New(hold: 400);
        machine.Handle(HotkeyInput.Down(Ms(0)));

        Assert.Equal(HotkeyCommand.None, machine.Handle(HotkeyInput.Tick(Ms(399))).Command);
        Assert.Equal(HotkeyCommand.PromoteToRecording, machine.Handle(HotkeyInput.Tick(Ms(400))).Command);
    }

    [Fact]
    public void AHoldLongerThanTheThresholdIsNotLostWhenNoTickArrived()
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));

        var response = machine.Handle(HotkeyInput.Up(Ms(900)));

        Assert.Equal(HotkeyCommand.StopAndSubmit, response.Command);
        Assert.Equal(RecordingMode.Hold, response.Mode);
    }

    // ---------------- Double tap / hands-free ----------------

    [Fact]
    public void TwoQuickTapsStartHandsFree()
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));
        machine.Handle(HotkeyInput.Up(Ms(80)));
        machine.Handle(HotkeyInput.Down(Ms(300)));

        var response = machine.Handle(HotkeyInput.Up(Ms(360)));

        Assert.Equal(HotkeyCommand.BeginHandsFree, response.Command);
        Assert.Equal(RecordingMode.HandsFree, response.Mode);
        Assert.Equal(RecorderState.HandsFree, machine.State);
    }

    [Fact]
    public void TheDoubleTapWindowIsMeasuredPressToPress()
    {
        var machine = New(doubleTap: 350);
        machine.Handle(HotkeyInput.Down(Ms(0)));
        machine.Handle(HotkeyInput.Up(Ms(80)));

        // Second press at 351 ms: just outside the window, even though the gap between the
        // release and this press is only 271 ms.
        machine.Handle(HotkeyInput.Down(Ms(351)));
        var response = machine.Handle(HotkeyInput.Up(Ms(400)));

        Assert.Equal(HotkeyCommand.DiscardArmed, response.Command);
        Assert.Equal(RecorderState.Idle, machine.State);
    }

    [Fact]
    public void TwoSlowTapsStayIdle()
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));
        machine.Handle(HotkeyInput.Up(Ms(80)));
        machine.Handle(HotkeyInput.Down(Ms(1000)));

        Assert.Equal(HotkeyCommand.DiscardArmed, machine.Handle(HotkeyInput.Up(Ms(1060))).Command);
    }

    [Fact]
    public void AThirdTapAfterHandsFreeStartsCleanly()
    {
        var machine = HandsFree(out _);

        // Stop tap.
        machine.Handle(HotkeyInput.Down(Ms(1000)));
        Assert.Equal(HotkeyCommand.StopAndSubmit, machine.Handle(HotkeyInput.Up(Ms(1050))).Command);

        // A single later tap must not immediately re-enter hands-free.
        machine.Handle(HotkeyInput.Down(Ms(1100)));
        Assert.Equal(HotkeyCommand.DiscardArmed, machine.Handle(HotkeyInput.Up(Ms(1150))).Command);
        Assert.Equal(RecorderState.Idle, machine.State);
    }

    [Fact]
    public void AShortcutClearsThePendingTapSoItCannotPairIntoHandsFree()
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));
        machine.Handle(HotkeyInput.OtherKey(Ms(50)));
        machine.Handle(HotkeyInput.Up(Ms(100)));

        machine.Handle(HotkeyInput.Down(Ms(200)));
        var response = machine.Handle(HotkeyInput.Up(Ms(260)));

        Assert.Equal(HotkeyCommand.DiscardArmed, response.Command);
        Assert.Equal(RecorderState.Idle, machine.State);
    }

    // ---------------- Recording (hold) ----------------

    [Fact]
    public void ReleasingTheHotkeySubmitsTheRecording()
    {
        var machine = Recording(out _);

        var response = machine.Handle(HotkeyInput.Up(Ms(2000)));

        Assert.Equal(HotkeyCommand.StopAndSubmit, response.Command);
        Assert.Equal(RecordingMode.Hold, response.Mode);
        Assert.Equal(RecorderState.Idle, machine.State);
    }

    [Fact]
    public void EscapeWhileRecordingCancelsAndIsSwallowed()
    {
        var machine = Recording(out _);

        var response = machine.Handle(HotkeyInput.Cancel(Ms(2000)));

        Assert.Equal(HotkeyCommand.CancelRecording, response.Command);
        Assert.True(response.Swallow);
        Assert.Equal(RecorderState.Idle, machine.State);
    }

    [Fact]
    public void AShortcutKeyMidRecordingBinsTheAudio()
    {
        var machine = Recording(out _);

        var response = machine.Handle(HotkeyInput.OtherKey(Ms(2000)));

        Assert.Equal(HotkeyCommand.DiscardRecording, response.Command);
        Assert.Equal(RecorderState.Idle, machine.State);
        Assert.False(response.Swallow);
    }

    [Fact]
    public void AutoRepeatWhileRecordingIsIgnored()
    {
        var machine = Recording(out _);

        Assert.Equal(HotkeyCommand.None, machine.Handle(HotkeyInput.Down(Ms(400))).Command);
        Assert.Equal(RecorderState.Recording, machine.State);
    }

    [Fact]
    public void AHoldRecordingHasNoTimeCap()
    {
        var machine = Recording(out _);

        Assert.Equal(HotkeyCommand.None, machine.Handle(HotkeyInput.Tick(TimeSpan.FromMinutes(30))).Command);
        Assert.Equal(RecorderState.Recording, machine.State);
    }

    // ---------------- Hands-free ----------------

    [Fact]
    public void ASingleTapStopsHandsFree()
    {
        var machine = HandsFree(out _);
        machine.Handle(HotkeyInput.Down(Ms(2000)));

        var response = machine.Handle(HotkeyInput.Up(Ms(2080)));

        Assert.Equal(HotkeyCommand.StopAndSubmit, response.Command);
        Assert.Equal(RecordingMode.HandsFree, response.Mode);
        Assert.Equal(RecorderState.Idle, machine.State);
    }

    [Fact]
    public void AShortcutInHandsFreeDoesNotStopTheRecording()
    {
        var machine = HandsFree(out _);
        machine.Handle(HotkeyInput.Down(Ms(2000)));
        machine.Handle(HotkeyInput.OtherKey(Ms(2030)));

        var response = machine.Handle(HotkeyInput.Up(Ms(2070)));

        Assert.Equal(HotkeyCommand.None, response.Command);
        Assert.Equal(RecorderState.HandsFree, machine.State);
    }

    [Fact]
    public void TypingDuringHandsFreeIsIgnored()
    {
        var machine = HandsFree(out _);

        Assert.Equal(HotkeyCommand.None, machine.Handle(HotkeyInput.OtherKey(Ms(2000))).Command);
        Assert.Equal(RecorderState.HandsFree, machine.State);
    }

    [Fact]
    public void ALongHoldInHandsFreeDoesNotStopIt()
    {
        var machine = HandsFree(out _);
        machine.Handle(HotkeyInput.Down(Ms(2000)));

        var response = machine.Handle(HotkeyInput.Up(Ms(2400)));

        Assert.Equal(HotkeyCommand.None, response.Command);
        Assert.Equal(RecorderState.HandsFree, machine.State);
    }

    [Fact]
    public void EscapeCancelsHandsFreeAndIsSwallowed()
    {
        var machine = HandsFree(out _);

        var response = machine.Handle(HotkeyInput.Cancel(Ms(2000)));

        Assert.Equal(HotkeyCommand.CancelRecording, response.Command);
        Assert.Equal(RecordingMode.HandsFree, response.Mode);
        Assert.True(response.Swallow);
        Assert.Equal(RecorderState.Idle, machine.State);
    }

    [Fact]
    public void HandsFreeStopsItselfAtTheCap()
    {
        var machine = HandsFree(out _);

        Assert.Equal(HotkeyCommand.None, machine.Handle(HotkeyInput.Tick(TimeSpan.FromSeconds(299))).Command);

        var response = machine.Handle(HotkeyInput.Tick(TimeSpan.FromSeconds(300.3)));

        Assert.Equal(HotkeyCommand.StopAndSubmit, response.Command);
        Assert.Equal(RecordingMode.HandsFree, response.Mode);
        Assert.Equal(RecorderState.Idle, machine.State);
    }

    [Fact]
    public void TheHandsFreeCapIsMeasuredFromWhenItStarted()
    {
        var machine = New(handsFreeSeconds: 10);
        machine.Handle(HotkeyInput.Down(Ms(5_000)));
        machine.Handle(HotkeyInput.Up(Ms(5_080)));
        machine.Handle(HotkeyInput.Down(Ms(5_200)));
        machine.Handle(HotkeyInput.Up(Ms(5_260)));
        Assert.Equal(RecorderState.HandsFree, machine.State);

        Assert.Equal(HotkeyCommand.None, machine.Handle(HotkeyInput.Tick(Ms(15_000))).Command);
        Assert.Equal(HotkeyCommand.StopAndSubmit, machine.Handle(HotkeyInput.Tick(Ms(15_260))).Command);
    }

    // ---------------- Lost key-ups (elevated windows) ----------------

    [Fact]
    public void ALostKeyUpDuringRecordingIsNoticedAndTheDictationIsSubmitted()
    {
        // Releasing the hotkey while an admin window has focus never reaches the hook, so the
        // machine would otherwise record forever. The audio should still be submitted.
        var machine = Recording(out _);

        var response = machine.SyncHotkeyState(physicallyDown: false, Ms(3000));

        Assert.Equal(HotkeyCommand.StopAndSubmit, response.Command);
        Assert.Equal(RecordingMode.Hold, response.Mode);
        Assert.Equal(RecorderState.Idle, machine.State);
    }

    [Fact]
    public void SyncDoesNothingWhileTheKeyIsGenuinelyHeld()
    {
        var machine = Recording(out _);

        Assert.Equal(HotkeyCommand.None, machine.SyncHotkeyState(physicallyDown: true, Ms(3000)).Command);
        Assert.Equal(RecorderState.Recording, machine.State);
    }

    [Fact]
    public void SyncDoesNothingWhenTheKeyWasNeverDown()
    {
        var machine = New();

        Assert.Equal(HotkeyCommand.None, machine.SyncHotkeyState(physicallyDown: false, Ms(100)).Command);
        Assert.Equal(RecorderState.Idle, machine.State);
    }

    [Fact]
    public void AfterCancellingAStuckRecordingTheNextPressStillWorks()
    {
        // The reported sequence: hold, switch to an admin window, release there (key-up lost),
        // come back, press Esc. The next press was being swallowed as an auto-repeat.
        var machine = Recording(out _);
        machine.Handle(HotkeyInput.Cancel(Ms(4000)));
        Assert.Equal(RecorderState.Idle, machine.State);
        Assert.True(machine.BelievesHotkeyIsDown);

        // A pulse notices the key is not really held any more.
        machine.SyncHotkeyState(physicallyDown: false, Ms(4100));
        Assert.False(machine.BelievesHotkeyIsDown);

        var response = machine.Handle(HotkeyInput.Down(Ms(5000)));

        Assert.Equal(HotkeyCommand.BeginArmedCapture, response.Command);
        Assert.Equal(RecorderState.ArmedHold, machine.State);
    }

    [Fact]
    public void TicksKeepRunningWhileTheHotkeyIsBelievedHeld()
    {
        // Otherwise nothing would ever pulse the machine to notice the lost key-up.
        var machine = Recording(out _);
        Assert.True(machine.NeedsTicks);

        machine.Handle(HotkeyInput.Cancel(Ms(4000)));

        Assert.Equal(RecorderState.Idle, machine.State);
        Assert.True(machine.NeedsTicks);

        machine.SyncHotkeyState(physicallyDown: false, Ms(4100));

        Assert.False(machine.NeedsTicks);
    }

    [Fact]
    public void ALostKeyUpAfterAShortcutIsAlsoCleared()
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));
        machine.Handle(HotkeyInput.OtherKey(Ms(50)));
        Assert.Equal(RecorderState.Idle, machine.State);
        Assert.True(machine.BelievesHotkeyIsDown);

        machine.SyncHotkeyState(physicallyDown: false, Ms(500));

        Assert.False(machine.BelievesHotkeyIsDown);
        Assert.Equal(HotkeyCommand.BeginArmedCapture, machine.Handle(HotkeyInput.Down(Ms(900))).Command);
    }

    [Fact]
    public void ForceIdleAlsoForgetsThatTheHotkeyWasHeld()
    {
        var machine = Recording(out _);

        machine.ForceIdle();

        Assert.False(machine.BelievesHotkeyIsDown);
        Assert.Equal(HotkeyCommand.BeginArmedCapture, machine.Handle(HotkeyInput.Down(Ms(9000))).Command);
    }

    // ---------------- Housekeeping ----------------

    [Fact]
    public void TicksAreOnlyNeededWhileThereIsSomethingToWatch()
    {
        var machine = New();
        Assert.False(machine.NeedsTicks);

        machine.Handle(HotkeyInput.Down(Ms(0)));
        Assert.True(machine.NeedsTicks);

        // Promoted to Recording: still ticking, both for the key-state check and so a lost
        // key-up cannot strand the recording.
        machine.Handle(HotkeyInput.Tick(Ms(250)));
        Assert.True(machine.NeedsTicks);

        machine.Handle(HotkeyInput.Up(Ms(2000)));
        Assert.False(machine.NeedsTicks);
    }

    [Fact]
    public void ForceIdleRecoversFromAnyState()
    {
        var machine = HandsFree(out _);

        machine.ForceIdle();

        Assert.Equal(RecorderState.Idle, machine.State);
        Assert.Equal(HotkeyCommand.BeginArmedCapture, machine.Handle(HotkeyInput.Down(Ms(9_000))).Command);
    }

    [Fact]
    public void ForceIdleClearsAPendingTapSoHandsFreeDoesNotTriggerByAccident()
    {
        var machine = New();
        machine.Handle(HotkeyInput.Down(Ms(0)));
        machine.Handle(HotkeyInput.Up(Ms(80)));

        machine.ForceIdle();

        machine.Handle(HotkeyInput.Down(Ms(200)));
        Assert.Equal(HotkeyCommand.DiscardArmed, machine.Handle(HotkeyInput.Up(Ms(260))).Command);
    }
}
