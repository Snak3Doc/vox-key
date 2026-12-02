using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Threading;
using VoxKey.Core.Logging;

namespace VoxKey.App.Interop;

/// <summary>
/// Answers the two questions the paste step asks about the window that has focus: is it a
/// place text can go at all, and is it running with more privilege than we are (spec §6.5).
/// </summary>
internal static class ForegroundWindowInfo
{
    /// <summary>Shell surfaces that look like windows but have nowhere to paste into.</summary>
    private static readonly HashSet<string> NonTextWindowClasses = new(StringComparer.Ordinal)
    {
        "Progman",              // the desktop
        "WorkerW",              // the desktop's wallpaper host
        "Shell_TrayWnd",        // the taskbar
        "Shell_SecondaryTrayWnd", // the taskbar on other monitors
    };

    internal static HWND Current() => PInvoke.GetForegroundWindow();

    /// <summary>True for the desktop, the taskbar, or no foreground window at all.</summary>
    internal static bool IsNonTextWindow(HWND window)
    {
        if (window.IsNull)
        {
            return true;
        }

        var className = GetClassName(window);
        return className is null || NonTextWindowClasses.Contains(className);
    }

    internal static unsafe string? GetClassName(HWND window)
    {
        Span<char> buffer = stackalloc char[256];
        fixed (char* pointer = buffer)
        {
            var length = PInvoke.GetClassName(window, pointer, buffer.Length);
            return length > 0 ? new string(buffer[..length]) : null;
        }
    }

    /// <summary>
    /// True when the window's process runs at a higher integrity level than this one, or when
    /// it refuses to be opened for that reason — both mean SendInput will be ignored.
    /// </summary>
    internal static unsafe bool IsElevatedRelativeToUs(HWND window, IAppLog log)
    {
        if (window.IsNull)
        {
            return false;
        }

        uint processId = 0;
        _ = PInvoke.GetWindowThreadProcessId(window, &processId);
        if (processId == 0)
        {
            return false;
        }

        using var process = PInvoke.OpenProcess_SafeHandle(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);

        if (process is null || process.IsInvalid)
        {
            const int accessDenied = 5; // ERROR_ACCESS_DENIED
            var error = Marshal.GetLastWin32Error();
            if (error == accessDenied)
            {
                // A medium-integrity process cannot open a high-integrity one. That refusal is
                // itself the answer.
                return true;
            }

            log.Warn($"Could not inspect the foreground process (Win32 error {error}).");
            return false;
        }

        var theirs = TryGetIntegrityLevel(process, log);
        if (theirs is null)
        {
            return false;
        }

        var ours = TryGetIntegrityLevel(PInvoke.GetCurrentProcess_SafeHandle(), log) ?? PInvoke.SECURITY_MANDATORY_MEDIUM_RID;
        return theirs > ours;
    }

    private static unsafe uint? TryGetIntegrityLevel(SafeHandle process, IAppLog log)
    {
        if (!PInvoke.OpenProcessToken(process, TOKEN_ACCESS_MASK.TOKEN_QUERY, out var token))
        {
            return null;
        }

        using (token)
        {
            uint needed = 0;
            PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, null, 0, out needed);
            if (needed == 0)
            {
                return null;
            }

            var buffer = new byte[needed];
            fixed (byte* pointer = buffer)
            {
                if (!PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, pointer, needed, out _))
                {
                    log.Warn($"GetTokenInformation failed (Win32 error {Marshal.GetLastWin32Error()}).");
                    return null;
                }

                var label = (TOKEN_MANDATORY_LABEL*)pointer;
                var sid = (PSID)label->Label.Sid;
                var count = PInvoke.GetSidSubAuthorityCount(sid);
                if (count is null || *count == 0)
                {
                    return null;
                }

                return *PInvoke.GetSidSubAuthority(sid, (uint)(*count - 1));
            }
        }
    }
}
