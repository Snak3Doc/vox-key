using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace VoxKey.App.Interop;

/// <summary>
/// Window-style and placement plumbing for the overlay pill (spec §6.7). Works in physical
/// pixels throughout, because the overlay has to land correctly on a monitor whose scaling
/// differs from the one WPF currently thinks the window is on.
/// </summary>
internal static class OverlayPlacement
{
    /// <summary>Gap between the bottom of the pill and the bottom of the work area, at 100%.</summary>
    internal const double BottomMarginDiu = 24.0;

    /// <summary>
    /// Makes the window click-through, unfocusable and invisible to Alt+Tab. Must be called
    /// once the handle exists (SourceInitialized).
    /// </summary>
    internal static void MakeClickThroughToolWindow(nint handle)
    {
        var current = (WINDOW_EX_STYLE)PInvoke.GetWindowLongPtr((HWND)handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);

        var wanted = current
                     | WINDOW_EX_STYLE.WS_EX_NOACTIVATE
                     | WINDOW_EX_STYLE.WS_EX_TRANSPARENT
                     | WINDOW_EX_STYLE.WS_EX_TOOLWINDOW
                     | WINDOW_EX_STYLE.WS_EX_LAYERED;

        PInvoke.SetWindowLongPtr((HWND)handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, (nint)wanted);
    }

    /// <summary>Puts the window back on top without activating or moving it.</summary>
    internal static void ReassertTopmost(nint handle)
    {
        PInvoke.SetWindowPos(
            (HWND)handle,
            HWND.HWND_TOPMOST,
            0, 0, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW);
    }

    /// <summary>
    /// Centres the window near the bottom of the work area of the monitor holding the
    /// foreground window — which is where the user is looking, not necessarily where the
    /// overlay currently is.
    /// </summary>
    internal static void CentreAboveTaskbar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == nint.Zero)
        {
            return;
        }

        if (!TryGetTargetWorkArea(out var work, out var scale))
        {
            return;
        }

        // ActualWidth/Height are in the *window's* DIUs; convert with the window's own scale.
        var ownScale = VisualTreeHelper.GetDpi(window).DpiScaleX;
        var widthPx = (int)Math.Round(window.ActualWidth * ownScale);
        var heightPx = (int)Math.Round(window.ActualHeight * ownScale);
        if (widthPx <= 0 || heightPx <= 0)
        {
            return;
        }

        var x = work.left + ((work.right - work.left - widthPx) / 2);
        var y = work.bottom - heightPx - (int)Math.Round(BottomMarginDiu * scale);

        PInvoke.SetWindowPos(
            (HWND)handle,
            HWND.HWND_TOPMOST,
            x, y, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
            SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW);
    }

    private static bool TryGetTargetWorkArea(out RECT work, out double scale)
    {
        work = default;
        scale = 1.0;

        var foreground = PInvoke.GetForegroundWindow();
        var monitor = PInvoke.MonitorFromWindow(foreground, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        if (monitor.IsNull)
        {
            return false;
        }

        var info = new MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        if (!PInvoke.GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        work = info.rcWork;

        if (PInvoke.GetDpiForMonitor(monitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out var dpiX, out _).Succeeded)
        {
            scale = dpiX / 96.0;
        }

        return true;
    }
}
