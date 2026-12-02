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

    private const int AccessDenied = 5; // ERROR_ACCESS_DENIED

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
            var error = Marshal.GetLastWin32Error();
            if (error == AccessDenied)
            {
                return true;
            }

            log.Warn($"Could not inspect the foreground process (Win32 error {error}).");
            return false;
        }

        // PROCESS_QUERY_LIMITED_INFORMATION is granted across integrity levels on purpose, so
        // opening an elevated process succeeds and tells us nothing. Reading its *token* is
        // what gets refused, and that refusal is the answer the spec means by "the process
        // can't be opened for that reason" (§6.5).
        var theirs = TryGetIntegrityLevel(process, log, out var denied);
        if (denied)
        {
            return true;
        }

        if (theirs is null)
        {
            return false;
        }

        var ours = TryGetIntegrityLevel(PInvoke.GetCurrentProcess_SafeHandle(), log, out _)
                   ?? PInvoke.SECURITY_MANDATORY_MEDIUM_RID;

        return theirs > ours;
    }

    /// <summary>
    /// Reads a process's integrity level. <paramref name="accessDenied"/> is set when the
    /// token could not be opened because the target outranks us, which is itself conclusive.
    /// </summary>
    private static unsafe uint? TryGetIntegrityLevel(SafeHandle process, IAppLog log, out bool accessDenied)
    {
        accessDenied = false;

        if (!PInvoke.OpenProcessToken(process, TOKEN_ACCESS_MASK.TOKEN_QUERY, out var token))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == AccessDenied)
            {
                accessDenied = true;
            }
            else
            {
                log.Warn($"Could not open the foreground process token (Win32 error {error}).");
            }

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
