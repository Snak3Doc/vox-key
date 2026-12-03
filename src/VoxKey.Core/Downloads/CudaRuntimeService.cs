using System.IO.Compression;
using VoxKey.Core.Gpu;
using VoxKey.Core.Logging;

namespace VoxKey.Core.Downloads;

/// <summary>
/// Installs the CUDA build of llama.cpp that this machine's GPU can actually use, along with
/// the NVIDIA libraries it links against.
///
/// Nothing here is bundled, for two reasons. The libraries differ per CUDA generation and
/// shipping both would mean 670 MB in the installer for 512 MB nobody uses. And NVIDIA's
/// cuBLAS is their redistributable, so having the user's machine fetch it from NVIDIA avoids
/// redistributing it at all (decisions 29, 32, 33).
///
/// Without any of this llama.cpp still runs, on the CPU, at roughly ten seconds a dictation
/// instead of half a second.
/// </summary>
public sealed class CudaRuntimeService
{
    /// <summary>
    /// Shipped in the CPU backend but not in either CUDA one, while ggml.dll imports it — so
    /// the downloaded folder is incomplete until this is copied across from the app.
    /// </summary>
    public const string SharedCpuLibrary = "ggml-cpu.dll";

    private readonly string _root;
    private readonly IAppLog _log;
    private readonly HttpClient _http;

    public CudaRuntimeService(string? root = null, HttpClient? http = null, IAppLog? log = null)
    {
        _root = root ?? Path.Combine(AppPaths.LocalData, "runtime");
        _log = log ?? NullLog.Instance;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(60) };
    }

    /// <summary>Where a flavour's libraries live once installed.</summary>
    public string DirectoryFor(CudaFlavour flavour) => Path.Combine(_root, flavour.Id);

    /// <summary>True when every library the flavour needs is present and non-empty.</summary>
    public bool IsInstalled(CudaFlavour flavour)
    {
        var directory = DirectoryFor(flavour);

        return flavour.AllLibraries
            .Append(SharedCpuLibrary)
            .All(name => IsPresent(Path.Combine(directory, name)));
    }

    /// <summary>
    /// Downloads and unpacks everything the flavour needs. Each archive is checksum-verified
    /// before anything is taken out of it, and deleted afterwards.
    /// </summary>
    public async Task InstallAsync(
        CudaFlavour flavour,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(flavour);

        var directory = DirectoryFor(flavour);
        Directory.CreateDirectory(directory);

        var downloader = new FileDownloader(_http, _log);
        var received = 0L;

        foreach (var package in flavour.AllPackages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (package.Libraries.All(name => IsPresent(Path.Combine(directory, name))))
            {
                received += package.Bytes;
                progress?.Report(new DownloadProgress(flavour.Id, package.DisplayName, received, flavour.TotalBytes));
                continue;
            }

            var archive = Path.Combine(directory, $"{Sanitise(package.DisplayName)}.archive");
            var alreadyDone = received;

            await downloader.DownloadAsync(
                package.Url, archive, package.Bytes, package.Sha256, package.DisplayName,
                // Report against the whole job, so one bar covers all the packages.
                new Progress<DownloadProgress>(update => progress?.Report(
                    new DownloadProgress(flavour.Id, package.DisplayName,
                        alreadyDone + update.BytesReceived, flavour.TotalBytes))),
                flavour.Id,
                cancellationToken).ConfigureAwait(false);

            try
            {
                Extract(archive, directory, package);
            }
            finally
            {
                TryDelete(archive);
            }

            received += package.Bytes;
            progress?.Report(new DownloadProgress(flavour.Id, package.DisplayName, received, flavour.TotalBytes));
        }

        CopySharedCpuLibrary(directory);

        var missing = flavour.AllLibraries
            .Append(SharedCpuLibrary)
            .Where(name => !IsPresent(Path.Combine(directory, name)))
            .ToArray();

        if (missing.Length > 0)
        {
            throw new ModelDownloadException(
                $"The {flavour.Id} download finished but {string.Join(", ", missing)} " +
                "did not end up in place.");
        }

        _log.Info($"{flavour.Id} runtime installed to {directory}.");
    }

    /// <summary>
    /// ggml.dll imports ggml-cpu.dll, which neither CUDA package ships — it comes with the
    /// CPU backend that is bundled with the app. Without it the CUDA folder will not load at
    /// all, which is a mistake this project has already made once (decision 31).
    /// </summary>
    private void CopySharedCpuLibrary(string directory)
    {
        var target = Path.Combine(directory, SharedCpuLibrary);
        if (IsPresent(target))
        {
            return;
        }

        var source = FindBundledCpuLibrary();
        if (source is null)
        {
            _log.Error($"Could not find {SharedCpuLibrary} in the app's CPU backend; " +
                       "the CUDA backend will not load without it.");
            return;
        }

        File.Copy(source, target, overwrite: true);
        _log.Info($"Copied {SharedCpuLibrary} into the {Path.GetFileName(directory)} folder.");
    }

    private static string? FindBundledCpuLibrary()
    {
        var natives = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native");
        if (!Directory.Exists(natives))
        {
            return null;
        }

        // Any CPU variant's copy will do; they differ only in instruction set.
        return Directory
            .EnumerateFiles(natives, SharedCpuLibrary, SearchOption.AllDirectories)
            .FirstOrDefault();
    }

    private void Extract(string archivePath, string directory, CudaPackage package)
    {
        using var zip = ZipFile.OpenRead(archivePath);

        foreach (var wanted in package.Libraries)
        {
            // Match on the leaf name only: paths inside an archive are never trusted.
            var entry = zip.Entries.FirstOrDefault(e =>
                string.Equals(Path.GetFileName(e.FullName), wanted, StringComparison.OrdinalIgnoreCase))
                ?? throw new ModelDownloadException($"{package.DisplayName} is missing {wanted}.");

            entry.ExtractToFile(Path.Combine(directory, wanted), overwrite: true);
            _log.Info($"Extracted {wanted} ({entry.Length:N0} bytes).");
        }
    }

    private static bool IsPresent(string path) => File.Exists(path) && new FileInfo(path).Length > 0;

    private static string Sanitise(string name) =>
        string.Concat(name.Select(c => char.IsLetterOrDigit(c) ? c : '-'));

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
