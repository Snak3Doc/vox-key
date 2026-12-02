using VoxKey.Core.Models;
using VoxKey.Core.Settings;

namespace VoxKey.Core.Tray;

public enum TrayIconVariant
{
    Idle,
    Recording,
    Error,
}

/// <summary>The tray menu's non-clickable status line plus the icon that goes with it.</summary>
public sealed record TrayStatus(string Text, TrayIconVariant Icon, string ToolTip);

/// <summary>
/// Turns app state into the one-line status shown in the tray menu and tooltip (spec §9.2).
/// Pure, so the wording is unit-tested rather than eyeballed.
/// </summary>
public static class TrayStatusBuilder
{
    public static TrayStatus Build(AppState state, AppSettings settings, bool llmAvailable)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(settings);

        var hotkey = FriendlyHotkeyName(settings.Hotkey.Key);

        // Errors win: the user needs to know something is wrong even while recording.
        if (state.Parakeet == ModelStatus.Error || state.Llm == ModelStatus.Error)
        {
            return new TrayStatus("Error – see Settings", TrayIconVariant.Error, "VoxKey – error, see Settings");
        }

        if (state.Recorder == RecorderState.HandsFree)
        {
            return new TrayStatus("Recording (hands-free)", TrayIconVariant.Recording, "VoxKey – recording");
        }

        if (state.Recorder == RecorderState.Recording)
        {
            return new TrayStatus("Recording", TrayIconVariant.Recording, "VoxKey – recording");
        }

        if (state.Parakeet == ModelStatus.Downloading)
        {
            return new TrayStatus("Downloading models…", TrayIconVariant.Idle, "VoxKey – downloading models");
        }

        if (state.Parakeet is ModelStatus.Loading or ModelStatus.NotInstalled)
        {
            return new TrayStatus("Loading models…", TrayIconVariant.Idle, "VoxKey – loading models");
        }

        if (state.QueuedJobs > 0)
        {
            var text = state.QueuedJobs == 1 ? "Tidying…" : $"Tidying… ({state.QueuedJobs} queued)";
            return new TrayStatus(text, TrayIconVariant.Idle, "VoxKey – tidying");
        }

        var notes = new List<string>();
        if (!settings.LlmCleanupEnabled || !llmAvailable)
        {
            notes.Add("AI cleanup off");
        }

        if (!string.IsNullOrWhiteSpace(state.StatusNote))
        {
            notes.Add(state.StatusNote!);
        }

        var ready = $"● Ready — hold {hotkey} to dictate";
        var line = notes.Count == 0 ? ready : $"{ready} · {string.Join(" · ", notes)}";
        return new TrayStatus(line, TrayIconVariant.Idle, $"VoxKey – ready, hold {hotkey}");
    }

    /// <summary>"RightCtrl" reads badly in a menu; "Right Ctrl" does not.</summary>
    public static string FriendlyHotkeyName(string key) => key switch
    {
        "RightCtrl" => "Right Ctrl",
        "LeftCtrl" => "Left Ctrl",
        "RightAlt" => "Right Alt",
        "LeftAlt" => "Left Alt",
        "RightShift" => "Right Shift",
        "LeftShift" => "Left Shift",
        _ => key,
    };
}
