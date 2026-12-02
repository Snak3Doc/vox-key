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
    private const int BufferSize = 1 << 20; // 1 MiB

    private readonly HttpClient _http;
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
        var finalPath = Path.Combine(directory, file.Name);
        var partialPath = finalPath + ".partial";

        var existing = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
        if (existing > file.Bytes)
        {
            // A stale or corrupt partial; start again rather than guess.
            _log.Warn($"Discarding an oversized partial download of {file.Name}.");
            File.Delete(partialPath);
            existing = 0;
        }

        if (existing < file.Bytes)
        {
            existing = await FetchAsync(file, partialPath, existing, model.Id, progress, cancellationToken)
                .ConfigureAwait(false);
        }

        if (existing != file.Bytes)
        {
            throw new ModelDownloadException(
                $"{file.Name} downloaded as {existing:N0} bytes but should be {file.Bytes:N0}.");
        }

        progress?.Report(new DownloadProgress(model.Id, file.Name, existing, file.Bytes));

        var actual = await ComputeSha256Async(partialPath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(partialPath);
            throw new ModelDownloadException(
                $"{file.Name} failed its checksum. The download was discarded; try again.");
        }

        File.Move(partialPath, finalPath, overwrite: true);
        _log.Info($"Downloaded and verified {model.Id}/{file.Name} ({file.Bytes:N0} bytes).");
    }

    private async Task<long> FetchAsync(
        ModelFile file,
        string partialPath,
        long resumeFrom,
        string modelId,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
        if (resumeFrom > 0)
        {
            request.Headers.Range = new RangeHeaderValue(resumeFrom, null);
            _log.Info($"Resuming {file.Name} from {resumeFrom:N0} bytes.");
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ModelDownloadException($"Could not reach the download server for {file.Name}.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ModelDownloadException($"The download of {file.Name} timed out.", ex);
        }

        using (response)
        {
            if (resumeFrom > 0 && response.StatusCode != HttpStatusCode.PartialContent)
            {
                // The server ignored our Range header, so the body starts from zero again.
                _log.Info($"{file.Name}: the server does not support resuming; starting over.");
                resumeFrom = 0;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new ModelDownloadException(
                    $"The server returned {(int)response.StatusCode} for {file.Name}.");
            }

            var mode = resumeFrom > 0 ? FileMode.Append : FileMode.Create;
            await using var output = new FileStream(partialPath, mode, FileAccess.Write, FileShare.None, BufferSize);
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

            var buffer = new byte[BufferSize];
            var received = resumeFrom;
            var lastReport = DateTime.UtcNow;

            while (true)
            {
                var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;

                // Throttled so a 2.6 GB download does not flood the UI thread.
                if ((DateTime.UtcNow - lastReport).TotalMilliseconds >= 100)
                {
                    lastReport = DateTime.UtcNow;
                    progress?.Report(new DownloadProgress(modelId, file.Name, received, file.Bytes));
                }
            }

            return received;
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }
}
