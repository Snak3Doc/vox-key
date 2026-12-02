using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;

namespace VoxKey.App.Interop;

/// <summary>Title-bar tweaks that WPF does not expose (spec §6.8).</summary>
internal static class WindowChrome
{
    /// <summary>
    /// Switches a window's non-client area between the light and dark title bar. Safe to call
    /// before the handle exists — it simply does nothing in that case, so call it again from
    /// SourceInitialized.
    /// </summary>
    internal static unsafe void SetDarkTitleBar(Window window, bool dark)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == nint.Zero)
        {
            return;
        }

        var value = dark ? 1 : 0;
        PInvoke.DwmSetWindowAttribute(
            (HWND)handle,
            DWMWINDOWATTRIBUTE.DWMWA_USE_IMMERSIVE_DARK_MODE,
            &value,
            (uint)Marshal.SizeOf<int>());
    }
}
