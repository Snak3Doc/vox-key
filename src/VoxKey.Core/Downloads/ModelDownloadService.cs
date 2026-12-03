using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using VoxKey.Core.Logging;

namespace VoxKey.Core.Downloads;

/// <summary>Progress for one file, reported as it downloads.</summary>
public sealed record DownloadProgress(
    string ModelId,
    string FileName,
    long BytesReceived,
    long TotalBytes)
{
    public double Fraction => TotalBytes > 0 ? Math.Clamp(BytesReceived / (double)TotalBytes, 0, 1) : 0;
}

public sealed class ModelDownloadException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>
/// First-run model downloader (spec §3.22, §10 step 22). Downloads resume into a
/// <c>.partial</c> file, every file is checked against the compiled-in SHA-256 before it is
/// renamed into place, and nothing unpinned is ever fetched.
/// </summary>
public sealed class ModelDownloadService
{
    private readonly HttpClient _http;
    private readonly FileDownloader _downloader;
    private readonly string _modelsDirectory;
    private readonly IAppLog _log;

    public ModelDownloadService(string? modelsDirectory = null, HttpClient? http = null, IAppLog? log = null)
    {
        _modelsDirectory = modelsDirectory ?? AppPaths.ModelsDirectory;
        _log = log ?? NullLog.Instance;

        _http = http ?? new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(30),
        };

        _downloader = new FileDownloader(_http, _log);
    }

    public string ModelsDirectory => _modelsDirectory;

    public string ManifestPath => Path.Combine(_modelsDirectory, "manifest.json");

    public string DirectoryFor(ModelDefinition model) => Path.Combine(_modelsDirectory, model.FolderName);

    /// <summary>
    /// True when every file is present, the right size and recorded as verified. A file whose
    /// checksum was never confirmed is treated as missing, so it gets re-downloaded.
    /// </summary>
    public bool IsInstalled(ModelDefinition model)
    {
        var manifest = ModelManifest.Load(ManifestPath, _log);
        return model.Files.All(file => IsFileInstalled(manifest, model, file));
    }

    public IReadOnlyList<ModelDefinition> MissingModels(bool includeLlm)
    {
        var wanted = includeLlm ? ModelCatalog.All : [ModelCatalog.Parakeet];
        return [.. wanted.Where(model => !IsInstalled(model))];
    }

    /// <summary>
    /// Downloads whatever is missing from one model and verifies it. Throws
    /// <see cref="ModelDownloadException"/> on anything the user could retry.
    /// </summary>
    public async Task DownloadAsync(
        ModelDefinition model,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);

        if (!model.IsPinned)
        {
            // Step 4 of the implementation order fills these in. Until then, refusing is the
            // only safe thing to do: an unverified multi-gigabyte download is exactly what the
            // checksum pinning exists to prevent.
            throw new ModelDownloadException(
                $"{model.DisplayName} has no pinned download URL and checksum yet. " +
                "Fill in ModelCatalog (spec §10 step 4) before first run.");
        }

        var directory = DirectoryFor(model);
        Directory.CreateDirectory(directory);

        var manifest = ModelManifest.Load(ManifestPath, _log);

        foreach (var file in model.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (IsFileInstalled(manifest, model, file))
            {
                progress?.Report(new DownloadProgress(model.Id, file.Name, file.Bytes, file.Bytes));
                continue;
            }

            await DownloadFileAsync(model, file, directory, progress, cancellationToken).ConfigureAwait(false);

            manifest.RecordVerified(model, file);
            manifest.Save(ManifestPath, _log);
        }

        _log.Info($"{model.DisplayName} is installed and verified.");
    }

    private bool IsFileInstalled(ModelManifest manifest, ModelDefinition model, ModelFile file)
    {
        var path = Path.Combine(DirectoryFor(model), file.Name);
        if (!File.Exists(path))
        {
            return false;
        }

        if (file.Bytes > 0 && new FileInfo(path).Length != file.Bytes)
        {
            return false;
        }

        return manifest.IsVerified(model.Id, file);
    }

    private async Task DownloadFileAsync(
        ModelDefinition model,
        ModelFile file,
        string directory,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        await _downloader.DownloadAsync(
            file.Url,
            Path.Combine(directory, file.Name),
            file.Bytes,
            file.Sha256!,
            file.Name,
            progress,
            model.Id,
            cancellationToken).ConfigureAwait(false);
    }
}
