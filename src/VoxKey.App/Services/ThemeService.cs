using System.Windows;
using Microsoft.Win32;
using VoxKey.App.Interop;
using VoxKey.Core.Logging;
using VoxKey.Core.Models;

namespace VoxKey.App.Services;

/// <summary>
/// Owns the app-level palette dictionary. "Follow Windows" reads AppsUseLightTheme and tracks
/// live changes, so Settings, dialogs, the tray menu and the overlay all repaint at once
/// (spec §6.8).
/// </summary>
public sealed class ThemeService : IDisposable
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightTheme = "AppsUseLightTheme";

    // Absolute pack URIs: a relative one resolves against the entry assembly, which breaks
    // as soon as anything other than VoxKey.exe hosts these windows (e.g. the UI preview tool).
    private static readonly Uri LightUri = new("pack://application:,,,/VoxKey;component/Themes/Light.xaml");
    private static readonly Uri DarkUri = new("pack://application:,,,/VoxKey;component/Themes/Dark.xaml");

    private readonly IAppLog _log;
    private AppTheme _selected = AppTheme.FollowWindows;
    private bool _disposed;

    public ThemeService(IAppLog? log = null)
    {
        _log = log ?? NullLog.Instance;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    /// <summary>Raised after the effective theme changes, on the UI thread.</summary>
    public event Action<bool>? ThemeChanged;

    /// <summary>What the user picked (which may be "follow Windows").</summary>
    public AppTheme Selected => _selected;

    /// <summary>What is actually on screen right now.</summary>
    public bool IsDark { get; private set; }

    public void Apply(AppTheme theme)
    {
        _selected = theme;
        var dark = theme switch
        {
            AppTheme.Light => false,
            AppTheme.Dark => true,
            _ => IsWindowsInDarkMode(),
        };

        ApplyResolved(dark);
    }

    /// <summary>Call from a window's constructor so it is born with the right title bar.</summary>
    public void Register(Window window)
    {
        WindowChrome.SetDarkTitleBar(window, IsDark);
        window.SourceInitialized += (_, _) => WindowChrome.SetDarkTitleBar(window, IsDark);
    }

    public static bool IsWindowsInDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue(AppsUseLightTheme) is int value && value == 0;
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }

    private void ApplyResolved(bool dark)
    {
        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        var dictionaries = application.Resources.MergedDictionaries;
        var wanted = new ResourceDictionary { Source = dark ? DarkUri : LightUri };

        // The palette always sits at index 0; Shared.xaml (index 1) resolves its colours from it
        // through DynamicResource, so replacing this one entry repaints everything.
        if (dictionaries.Count == 0)
        {
            dictionaries.Add(wanted);
        }
        else
        {
            dictionaries[0] = wanted;
        }

        var changed = IsDark != dark;
        IsDark = dark;

        foreach (var window in application.Windows.OfType<Window>())
        {
            WindowChrome.SetDarkTitleBar(window, dark);
        }

        if (changed)
        {
            _log.Info($"Theme is now {(dark ? "dark" : "light")} (setting: {_selected}).");
            ThemeChanged?.Invoke(dark);
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle))
        {
            return;
        }

        if (_selected != AppTheme.FollowWindows)
        {
            return;
        }

        // Fires on a system thread; hop to the UI thread before touching resources.
        Application.Current?.Dispatcher.BeginInvoke(() => ApplyResolved(IsWindowsInDarkMode()));
    }
}
