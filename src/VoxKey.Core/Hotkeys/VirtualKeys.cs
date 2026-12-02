namespace VoxKey.Core.Hotkeys;

/// <summary>
/// Maps the virtual-key names used in settings.json to Win32 VK codes. Keeping this as a name
/// lookup rather than a hardcoded VK_RCONTROL is what lets a "Change…" button be added later
/// without touching the state machine (spec §12).
/// </summary>
public static class VirtualKeys
{
    public const ushort RightControl = 0xA3;
    public const ushort LeftControl = 0xA2;
    public const ushort Escape = 0x1B;

    private static readonly Dictionary<string, ushort> ByName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RightCtrl"] = RightControl,
        ["RightControl"] = RightControl,
        ["LeftCtrl"] = LeftControl,
        ["LeftControl"] = LeftControl,
        ["RightAlt"] = 0xA5,
        ["LeftAlt"] = 0xA4,
        ["RightShift"] = 0xA1,
        ["LeftShift"] = 0xA0,
        ["RightWin"] = 0x5C,
        ["LeftWin"] = 0x5B,
        ["Escape"] = Escape,
        ["Esc"] = Escape,
        ["Pause"] = 0x13,
        ["ScrollLock"] = 0x91,
        ["CapsLock"] = 0x14,
        ["F13"] = 0x7C,
        ["F14"] = 0x7D,
        ["F15"] = 0x7E,
        ["F16"] = 0x7F,
        ["F17"] = 0x80,
        ["F18"] = 0x81,
        ["F19"] = 0x82,
        ["F20"] = 0x83,
        ["F21"] = 0x84,
        ["F22"] = 0x85,
        ["F23"] = 0x86,
        ["F24"] = 0x87,
    };

    /// <summary>Returns the VK code, or <paramref name="fallback"/> for an unknown name.</summary>
    public static ushort Resolve(string? name, ushort fallback) =>
        name is not null && ByName.TryGetValue(name.Trim(), out var code) ? code : fallback;

    public static bool IsKnown(string? name) =>
        name is not null && ByName.ContainsKey(name.Trim());
}
