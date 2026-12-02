using VoxKey.Core.Models;

namespace VoxKey.Core.Settings;

/// <summary>
/// The push-to-talk key and its timings. Not editable in the v1 UI, but read from
/// settings.json so a "Change…" button can be added without touching the state machine
/// (spec §4, §12).
/// </summary>
public sealed class HotkeySettings
{
    public HotkeyKind Kind { get; set; } = HotkeyKind.ModifierOnly;

    /// <summary>Virtual-key name, e.g. "RightCtrl".</summary>
    public string Key { get; set; } = "RightCtrl";

    /// <summary>A hold shorter than this counts as a tap, not a recording.</summary>
    public int HoldThresholdMs { get; set; } = 250;

    /// <summary>Two taps whose key-down times are within this window are a double-tap.</summary>
    public int DoubleTapWindowMs { get; set; } = 350;

    public HotkeySettings Clone() => new()
    {
        Kind = Kind,
        Key = Key,
        HoldThresholdMs = HoldThresholdMs,
        DoubleTapWindowMs = DoubleTapWindowMs,
    };

    internal void Normalise()
    {
        if (string.IsNullOrWhiteSpace(Key))
        {
            Key = "RightCtrl";
        }

        HoldThresholdMs = Math.Clamp(HoldThresholdMs, 50, 2000);
        DoubleTapWindowMs = Math.Clamp(DoubleTapWindowMs, 100, 2000);
    }
}
