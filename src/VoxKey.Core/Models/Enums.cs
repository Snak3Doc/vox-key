namespace VoxKey.Core.Models;

/// <summary>How a recording was started.</summary>
public enum RecordingMode
{
    Hold,
    HandsFree,
}

/// <summary>The hotkey state machine's view of the world (spec §6.1).</summary>
public enum RecorderState
{
    Idle,
    ArmedHold,
    Recording,
    HandsFree,
}

/// <summary>Lifecycle of a downloadable model.</summary>
public enum ModelStatus
{
    NotInstalled,
    Downloading,
    Loading,
    Ready,
    Error,
}

/// <summary>What the overlay pill is showing (spec §9.1).</summary>
public enum OverlayState
{
    Hidden,
    Recording,
    HandsFree,
    Processing,
    NoTextField,
    AdminWindow,
    NothingHeard,
    Error,
}

/// <summary>How hard the LLM cleanup step edits the transcript (spec §6.4).</summary>
public enum CleanupLevel
{
    Light,

    /// <summary>Stretch goal: visible but not selectable in v1.</summary>
    Medium,
}

/// <summary>Theme selection (spec §6.8).</summary>
public enum AppTheme
{
    FollowWindows,
    Light,
    Dark,
}

/// <summary>Shape of the configured hotkey. Only <see cref="ModifierOnly"/> is wired up in v1.</summary>
public enum HotkeyKind
{
    ModifierOnly,
    Combo,
    MouseButton,
}
