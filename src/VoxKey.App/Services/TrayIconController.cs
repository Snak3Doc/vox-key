using System.Windows;
using System.Windows.Controls;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using VoxKey.Core.Logging;
using VoxKey.Core.Models;
using VoxKey.Core.Settings;
using VoxKey.Core.Tray;
using Drawing = System.Drawing;

namespace VoxKey.App.Services;

/// <summary>
/// The tray icon and its menu (spec §9.2). The menu is a WPF ContextMenu, so it picks up the
/// app theme like every other surface.
/// </summary>
public sealed class TrayIconController : IDisposable
{
    private readonly IAppLog _log;
    private readonly TaskbarIcon _icon;
    private readonly MenuItem _statusItem;
    private readonly MenuItem _copyItem;
    private readonly Dictionary<TrayIconVariant, Drawing.Icon> _icons = [];

    private TrayIconVariant _currentVariant = TrayIconVariant.Idle;
    private bool _disposed;

    public TrayIconController(IAppLog? log = null)
    {
        _log = log ?? NullLog.Instance;

        _icons[TrayIconVariant.Idle] = LoadIcon("voxkey.ico");
        _icons[TrayIconVariant.Recording] = LoadIcon("voxkey-recording.ico");
        _icons[TrayIconVariant.Error] = LoadIcon("voxkey-error.ico");

        _statusItem = new MenuItem
        {
            Header = "Starting…",
            IsEnabled = false,
            Style = (Style)Application.Current.FindResource("MenuItem.Status"),
        };

        _copyItem = new MenuItem { Header = "Copy last transcription", IsEnabled = false };
        _copyItem.Click += (_, _) => CopyLastRequested?.Invoke();

        var settingsItem = new MenuItem { Header = "Settings…" };
        settingsItem.Click += (_, _) => OpenSettingsRequested?.Invoke();

        var quitItem = new MenuItem { Header = "Quit" };
        quitItem.Click += (_, _) => QuitRequested?.Invoke();

        var menu = new ContextMenu();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(_copyItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(quitItem);

        _icon = new TaskbarIcon
        {
            Icon = _icons[TrayIconVariant.Idle],
            ToolTipText = "VoxKey",
            ContextMenu = menu,
            MenuActivation = PopupActivationMode.RightClick,
            NoLeftClickDelay = true,
        };

        _icon.TrayLeftMouseUp += (_, _) => OpenSettingsRequested?.Invoke();
        _icon.ForceCreate(enablesEfficiencyMode: false);
    }

    public event Action? OpenSettingsRequested;

    public event Action? CopyLastRequested;

    public event Action? QuitRequested;

    /// <summary>Refreshes the status line, tooltip, icon and the "Copy last" item's enabled state.</summary>
    public void Update(AppState state, AppSettings settings, bool llmAvailable)
    {
        if (_disposed)
        {
            return;
        }

        var status = TrayStatusBuilder.Build(state, settings, llmAvailable);

        _statusItem.Header = status.Text;
        _icon.ToolTipText = status.ToolTip;
        _copyItem.IsEnabled = !string.IsNullOrEmpty(state.LastFinalText);

        if (status.Icon != _currentVariant)
        {
            _currentVariant = status.Icon;
            _icon.UpdateIcon(_icons[status.Icon]);
        }
    }

    /// <summary>Used for the "your settings file was reset" notice (spec §5.1).</summary>
    public void ShowBalloon(string title, string message)
    {
        try
        {
            _icon.ShowNotification(title, message, NotificationIcon.Warning);
        }
        catch (InvalidOperationException ex)
        {
            _log.Warn($"Could not show a tray balloon: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _icon.Dispose();
        foreach (var icon in _icons.Values)
        {
            icon.Dispose();
        }
    }

    private static Drawing.Icon LoadIcon(string fileName)
    {
        var uri = new Uri($"pack://application:,,,/VoxKey;component/Assets/{fileName}");
        var info = Application.GetResourceStream(uri)
                   ?? throw new InvalidOperationException($"Missing packed resource: {fileName}");
        using var stream = info.Stream;
        return new Drawing.Icon(stream);
    }
}
