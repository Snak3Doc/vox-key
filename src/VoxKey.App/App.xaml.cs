using System.Windows;
using System.Windows.Threading;
using VoxKey.Core.Logging;
using VoxKey.Core.Startup;

namespace VoxKey.App;

public partial class App : Application
{
    private const string InstanceName = "VoxKey";

    private SingleInstanceGuard? _guard;
    private AppHost? _host;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Single instance: a second launch just tells the first one to open Settings
        // (spec §3.23).
        if (!SingleInstanceGuard.TryAcquire(InstanceName, null, out _guard))
        {
            SingleInstanceGuard.SignalExistingInstance(InstanceName, TimeSpan.FromSeconds(2));
            Shutdown();
            return;
        }

        _host = new AppHost();
        InstallExceptionHandlers(_host.Log);

        if (!_host.Start(_guard!))
        {
            Shutdown();
            return;
        }

        // --tray is what the Run registry entry passes, so a Windows-triggered launch stays
        // in the tray rather than opening Settings (spec §10 step 24).
        if (!e.Args.Contains(StartWithWindows.TrayArgument, StringComparer.OrdinalIgnoreCase))
        {
            _host.ShowSettings();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            _host.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        }

        _guard?.Dispose();
        base.OnExit(e);
    }

    /// <summary>
    /// Last-resort handlers (spec §10 step 25). A dictation failing must never take the tray
    /// app down, so UI-thread exceptions are logged and swallowed.
    /// </summary>
    private void InstallExceptionHandlers(IAppLog log)
    {
        DispatcherUnhandledException += (_, args) =>
        {
            log.Error("Unhandled exception on the UI thread.", args.Exception);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            log.Error("Unhandled exception.", args.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            log.Error("Unobserved task exception.", args.Exception);
            args.SetObserved();
        };
    }
}
