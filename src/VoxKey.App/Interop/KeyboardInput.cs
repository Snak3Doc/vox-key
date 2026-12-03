using Windows.Win32;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace VoxKey.App.Interop;

/// <summary>Synthetic keystrokes for the paste step (spec §6.5 steps 6).</summary>
internal static class KeyboardInput
{
    private static readonly VIRTUAL_KEY[] Modifiers =
    [
        VIRTUAL_KEY.VK_LSHIFT, VIRTUAL_KEY.VK_RSHIFT,
        VIRTUAL_KEY.VK_LCONTROL, VIRTUAL_KEY.VK_RCONTROL,
        VIRTUAL_KEY.VK_LMENU, VIRTUAL_KEY.VK_RMENU,
        VIRTUAL_KEY.VK_LWIN, VIRTUAL_KEY.VK_RWIN,
    ];

    /// <summary>
    /// Sends key-ups for any modifier Windows still thinks is held. Without this, a paste sent
    /// while the user is holding Shift arrives as Ctrl+Shift+V.
    /// </summary>
    internal static void ReleaseHeldModifiers()
    {
        var pressed = Modifiers.Where(IsDown).ToArray();
        if (pressed.Length == 0)
        {
            return;
        }

        Send([.. pressed.Select(key => KeyEvent(key, down: false))]);
    }

    /// <summary>Ctrl down, V down, V up, Ctrl up.</summary>
    internal static bool SendCtrlV()
    {
        INPUT[] inputs =
        [
            KeyEvent(VIRTUAL_KEY.VK_CONTROL, down: true),
            KeyEvent(VIRTUAL_KEY.VK_V, down: true),
            KeyEvent(VIRTUAL_KEY.VK_V, down: false),
            KeyEvent(VIRTUAL_KEY.VK_CONTROL, down: false),
        ];

        return Send(inputs) == inputs.Length;
    }

    private static bool IsDown(VIRTUAL_KEY key) => IsKeyDown((ushort)key);

    /// <summary>
    /// The keyboard's own view of a key, independent of anything the hook may have missed.
    /// </summary>
    internal static bool IsKeyDown(ushort virtualKey) =>
        (PInvoke.GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    private static unsafe uint Send(INPUT[] inputs) =>
        PInvoke.SendInput(inputs.AsSpan(), sizeof(INPUT));

    private static INPUT KeyEvent(VIRTUAL_KEY key, bool down) => new()
    {
        type = INPUT_TYPE.INPUT_KEYBOARD,
        Anonymous = new INPUT._Anonymous_e__Union
        {
            ki = new KEYBDINPUT
            {
                wVk = key,
                wScan = (ushort)PInvoke.MapVirtualKey((uint)key, MAP_VIRTUAL_KEY_TYPE.MAPVK_VK_TO_VSC),
                dwFlags = down ? 0 : KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP,
            },
        },
    };
}
