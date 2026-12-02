using Microsoft.Win32;
using VoxKey.Core.Logging;

namespace VoxKey.Core.Startup;

/// <summary>
/// The HKCU Run entry (spec §2, §3.19, §10 step 24). No admin rights needed, and the registry
/// — not settings.json — is the source of truth on load, because the user may have turned it
/// off in Task Manager.
/// </summary>
public sealed class StartWithWindows
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "VoxKey";

    /// <summary>Passed to the app so a Windows-triggered launch goes straight to the tray.</summary>
    public const string TrayArgument = "--tray";

    private readonly string _executablePath;
    private readonly IAppLog _log;

    public StartWithWindows(string? executablePath = null, IAppLog? log = null)
    {
        _executablePath = executablePath ?? Environment.ProcessPath ?? string.Empty;
        _log = log ?? NullLog.Instance;
    }

    /// <summary>The command line that would be registered.</summary>
    public string CommandLine => $"\"{_executablePath}\" {TrayArgument}";

    public bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(ValueName) is string value && value.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException or UnauthorizedAccessException)
        {
            _log.Warn($"Could not read the Run registry key: {ex.Message}");
            return false;
        }
    }

    /// <summary>Writes or removes the Run value. Returns false if the registry refused.</summary>
    public bool Set(bool enabled)
    {
        if (enabled && string.IsNullOrEmpty(_executablePath))
        {
            _log.Warn("Cannot enable start with Windows: the executable path is unknown.");
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return false;
            }

            if (enabled)
            {
                key.SetValue(ValueName, CommandLine, RegistryValueKind.String);
                _log.Info("Start with Windows enabled.");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                _log.Info("Start with Windows disabled.");
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException or UnauthorizedAccessException)
        {
            _log.Error("Could not update the Run registry key.", ex);
            return false;
        }
    }

    /// <summary>
    /// Reconciles settings.json with the registry at startup, with the registry winning, and
    /// refreshes a stale path (e.g. after the app was reinstalled elsewhere).
    /// </summary>
    public bool Reconcile(bool settingValue)
    {
        var registryValue = IsEnabled();

        if (registryValue != settingValue)
        {
            _log.Info($"Start with Windows: registry says {registryValue}, settings said {settingValue}; " +
                      "taking the registry as the truth.");
            return registryValue;
        }

        if (registryValue && !CurrentValueMatchesThisExecutable())
        {
            _log.Info("Refreshing the Run entry; it pointed somewhere else.");
            Set(true);
        }

        return registryValue;
    }

    private bool CurrentValueMatchesThisExecutable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(ValueName) is string value &&
                   string.Equals(value, CommandLine, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
