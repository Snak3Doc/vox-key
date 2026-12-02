namespace VoxKey.Core;

/// <summary>Well-known per-user locations (spec §5).</summary>
public static class AppPaths
{
    public const string AppFolderName = "VoxKey";

    /// <summary>%AppData%\VoxKey — small, roaming-friendly state.</summary>
    public static string RoamingData { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppFolderName);

    /// <summary>%LocalAppData%\VoxKey — large, machine-specific state.</summary>
    public static string LocalData { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolderName);

    public static string SettingsFile => Path.Combine(RoamingData, "settings.json");

    public static string ModelsDirectory => Path.Combine(LocalData, "models");

    public static string LogsDirectory => Path.Combine(LocalData, "logs");
}
