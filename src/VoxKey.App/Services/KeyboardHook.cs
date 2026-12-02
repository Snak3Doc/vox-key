using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;
using VoxKey.Core.Hotkeys;
using VoxKey.Core.Logging;

namespace VoxKey.App.Services;

/// <summary>
/// A WH_KEYBOARD_LL hook on its own thread with its own message loop (spec §6.1).
///
/// The callback does almost nothing: it classifies the key, decides in O(1) whether to swallow
/// it, raises an event and returns. Windows silently unhooks callbacks that take longer than
/// LowLevelHooksTimeout, so no real work happens here.
/// </summary>
public sealed class KeyboardHook : IDisposable
{
    private readonly IAppLog _log;
    private readonly HOOKPROC _callback;

    private Thread? _thread;
    private uint _threadId;
    private UnhookWindowsHookExSafeHandle? _hook;
    private volatile bool _running;

    private volatile uint _hotkeyVk = VirtualKeys.RightControl;
    private volatile uint _cancelVk = VirtualKeys.Escape;
    private volatile bool _swallowCancelKey;

    public KeyboardHook(IAppLog? log = null)
    {
        _log = log ?? NullLog.Instance;

        // Held in a field: if the delegate is collected, Windows calls into freed memory.
        _callback = HookCallback;
    }

    /// <summary>
    /// Raised on the hook thread for every event the app cares about. Handlers must do no real
    /// work — marshal to the UI thread and return.
    /// </summary>
    public event Action<HotkeyInput>? KeyEvent;

    /// <summary>
    /// Set while recording, so Esc is eaten instead of reaching the focused app (spec §3.5).
    /// Read inside the hook callback, so it has to stay a plain flag.
    /// </summary>
    public bool SwallowCancelKey
    {
        get => _swallowCancelKey;
        set => _swallowCancelKey = value;
    }

    public bool IsInstalled => _running;

    public void Configure(string hotkeyName, string cancelKeyName)
    {
        _hotkeyVk = VirtualKeys.Resolve(hotkeyName, VirtualKeys.RightControl);
        _cancelVk = VirtualKeys.Resolve(cancelKeyName, VirtualKeys.Escape);
    }

    public void Start()
    {
        if (_thread is not null)
        {
            return;
        }

        var ready = new ManualResetEventSlim(false);

        _thread = new Thread(() => Pump(ready))
        {
            IsBackground = true,
            Name = "VoxKey keyboard hook",
            Priority = ThreadPriority.AboveNormal,
        };

        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();

        if (!ready.Wait(TimeSpan.FromSeconds(5)))
        {
            _log.Error("The keyboard hook thread did not start in time.");
        }
    }

    public void Dispose()
    {
        if (_thread is null)
        {
            return;
        }

        if (_threadId != 0)
        {
            PInvoke.PostThreadMessage(_threadId, PInvoke.WM_QUIT, default, default);
        }

        _thread.Join(TimeSpan.FromSeconds(2));
        _thread = null;
    }

    private void Pump(ManualResetEventSlim ready)
    {
        _threadId = PInvoke.GetCurrentThreadId();

        try
        {
            _hook = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_KEYBOARD_LL, _callback, null, 0);

            if (_hook is null || _hook.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                _log.Error($"SetWindowsHookEx failed (Win32 error {error}). The hotkey will not work.");
                ready.Set();
                return;
            }

            _running = true;
            _log.Info("Keyboard hook installed.");
        }
        finally
        {
            ready.Set();
        }

        // A low-level hook needs a message loop on its own thread to be dispatched into.
        while (PInvoke.GetMessage(out var message, default, 0, 0))
        {
            PInvoke.TranslateMessage(in message);
            PInvoke.DispatchMessage(in message);
        }

        _running = false;
        _hook?.Dispose();
        _hook = null;
        _log.Info("Keyboard hook removed.");
    }

    private LRESULT HookCallback(int code, WPARAM wParam, LPARAM lParam)
    {
        if (code != 0)
        {
            return PInvoke.CallNextHookEx(null, code, wParam, lParam);
        }

        var message = (uint)wParam.Value;
        var isDown = message is PInvoke.WM_KEYDOWN or PInvoke.WM_SYSKEYDOWN;
        var isUp = message is PInvoke.WM_KEYUP or PInvoke.WM_SYSKEYUP;

        if (!isDown && !isUp)
        {
            return PInvoke.CallNextHookEx(null, code, wParam, lParam);
        }

        var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

        // Our own SendInput Ctrl+V comes back round through this hook. Reacting to it would
        // bin a recording that started while an earlier dictation was still pasting.
        if (data.flags.HasFlag(KBDLLHOOKSTRUCT_FLAGS.LLKHF_INJECTED))
        {
            return PInvoke.CallNextHookEx(null, code, wParam, lParam);
        }

        var vk = data.vkCode;
        var now = TimeSpan.FromMilliseconds(Environment.TickCount64);
        var swallow = false;

        if (vk == _hotkeyVk)
        {
            // Never swallowed, so Right Ctrl keeps working as a modifier (spec §3.4).
            Raise(new HotkeyInput(isDown ? HotkeyEventKind.HotkeyDown : HotkeyEventKind.HotkeyUp, now));
        }
        else if (vk == _cancelVk)
        {
            if (isDown)
            {
                swallow = _swallowCancelKey;
                Raise(new HotkeyInput(HotkeyEventKind.CancelKeyDown, now));
            }
            else
            {
                // Swallow the matching key-up too, so the target app never sees half a keypress.
                swallow = _swallowCancelKey;
            }
        }
        else if (isDown)
        {
            Raise(new HotkeyInput(HotkeyEventKind.OtherKeyDown, now));
        }

        return swallow ? new LRESULT(1) : PInvoke.CallNextHookEx(null, code, wParam, lParam);
    }

    private void Raise(HotkeyInput input)
    {
        try
        {
            KeyEvent?.Invoke(input);
        }
        catch (Exception ex)
        {
            // Throwing out of a hook callback would take the hook down with it.
            _log.Error("A keyboard hook handler threw.", ex);
        }
    }
}
