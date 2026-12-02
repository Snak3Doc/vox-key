using System.Text.Json;
using System.Text.Json.Serialization;
using VoxKey.Core.Logging;

namespace VoxKey.Core.Downloads;

public sealed class ManifestFile
{
    public required string Name { get; set; }

    public required string Url { get; set; }

    public required string Sha256 { get; set; }

    public long Bytes { get; set; }

    public bool Verified { get; set; }
}

public sealed class ManifestEntry
{
    public required string Id { get; set; }

    public List<ManifestFile> Files { get; set; } = [];

    public DateTimeOffset InstalledAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A record of what has been verified locally (spec §5.2). It is never trusted for *what* to
/// download — the compiled-in <see cref="ModelCatalog"/> is the only authority for that — so a
/// doctored manifest can at worst cause a re-verification.
/// </summary>
public sealed class ModelManifest
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public List<ManifestEntry> Models { get; set; } = [];

    public static ModelManifest Load(string path, IAppLog? log = null)
    {
        log ??= NullLog.Instance;

        if (!File.Exists(path))
        {
            return new ModelManifest();
        }

        try
        {
            return JsonSerializer.Deserialize<ModelManifest>(File.ReadAllText(path), JsonOptions)
                   ?? new ModelManifest();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            log.Warn($"models/manifest.json was unreadable ({ex.Message}); treating everything as unverified.");
            return new ModelManifest();
        }
    }

    public void Save(string path, IAppLog? log = null)
    {
        log ??= NullLog.Instance;

        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));

            if (File.Exists(path))
            {
                File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Error("Could not write models/manifest.json.", ex);
        }
    }

    public ManifestEntry? Find(string id) =>
        Models.FirstOrDefault(entry => string.Equals(entry.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True when the manifest records this exact file (same URL, size and checksum) as
    /// verified. The file on disk is still checked for existence and length by the caller.
    /// </summary>
    public bool IsVerified(string modelId, ModelFile file) =>
        Find(modelId)?.Files.Any(recorded =>
            recorded.Verified
            && string.Equals(recorded.Name, file.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(recorded.Url, file.Url, StringComparison.Ordinal)
            && string.Equals(recorded.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase)
            && recorded.Bytes == file.Bytes) == true;

    public void RecordVerified(ModelDefinition model, ModelFile file)
    {
        var entry = Find(model.Id);
        if (entry is null)
        {
            entry = new ManifestEntry { Id = model.Id };
            Models.Add(entry);
        }

        entry.Files.RemoveAll(recorded =>
            string.Equals(recorded.Name, file.Name, StringComparison.OrdinalIgnoreCase));

        entry.Files.Add(new ManifestFile
        {
            Name = file.Name,
            Url = file.Url,
            Sha256 = file.Sha256 ?? string.Empty,
            Bytes = file.Bytes,
            Verified = true,
        });

        entry.InstalledAt = DateTimeOffset.UtcNow;
    }
}
