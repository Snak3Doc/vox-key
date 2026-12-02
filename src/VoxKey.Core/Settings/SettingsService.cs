using System.Text.Json;
using System.Text.Json.Serialization;
using VoxKey.Core.Logging;

namespace VoxKey.Core.Settings;

/// <summary>
/// Loads and saves settings.json. Writes are atomic (temp file + replace), a corrupt file is
/// moved aside rather than thrown away, and every save normalises first (spec §5.1).
/// </summary>
public sealed class SettingsService
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly IAppLog _log;
    private readonly Lock _gate = new();

    public SettingsService(string? path = null, IAppLog? log = null)
    {
        _path = path ?? AppPaths.SettingsFile;
        _log = log ?? NullLog.Instance;
    }

    public string Path => _path;

    /// <summary>
    /// Set when the last <see cref="Load"/> found an unreadable file and moved it aside.
    /// The app shows a tray balloon for this.
    /// </summary>
    public string? CorruptBackupPath { get; private set; }

    public AppSettings Load()
    {
        lock (_gate)
        {
            CorruptBackupPath = null;

            if (!File.Exists(_path))
            {
                _log.Info("No settings file; writing defaults.");
                var defaults = new AppSettings();
                SaveCore(defaults);
                return defaults;
            }

            string json;
            try
            {
                json = File.ReadAllText(_path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Error("Could not read settings file; using defaults for this session.", ex);
                return new AppSettings();
            }

            try
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions)
                             ?? throw new JsonException("settings.json deserialised to null.");
                var migrated = Migrate(loaded);
                migrated.Normalise();

                if (migrated.SchemaVersion != AppSettings.CurrentSchemaVersion)
                {
                    migrated.SchemaVersion = AppSettings.CurrentSchemaVersion;
                    SaveCore(migrated);
                }

                return migrated;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
            {
                CorruptBackupPath = QuarantineCorruptFile(ex);
                var defaults = new AppSettings();
                SaveCore(defaults);
                return defaults;
            }
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            settings.Normalise();
            SaveCore(settings);
        }
    }

    /// <summary>
    /// Brings an older file up to the current schema. v1 is the first version, so there is
    /// nothing to do yet; the seam exists so a bump has an obvious home.
    /// </summary>
    private AppSettings Migrate(AppSettings settings)
    {
        if (settings.SchemaVersion > AppSettings.CurrentSchemaVersion)
        {
            _log.Warn($"settings.json is schema v{settings.SchemaVersion}, newer than this build (v{AppSettings.CurrentSchemaVersion}); reading it as-is.");
        }

        return settings;
    }

    private void SaveCore(AppSettings settings)
    {
        var directory = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = _path + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));

            if (File.Exists(_path))
            {
                File.Replace(temp, _path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, _path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("Could not write settings file.", ex);
            TryDelete(temp);
        }
    }

    private string? QuarantineCorruptFile(Exception cause)
    {
        var backup = System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(_path) ?? ".",
            $"settings.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");

        try
        {
            File.Move(_path, backup, overwrite: true);
            _log.Error($"settings.json was unreadable; moved to {System.IO.Path.GetFileName(backup)} and reset to defaults.", cause);
            return backup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("settings.json was unreadable and could not be moved aside.", ex);
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
