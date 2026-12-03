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

    /// <summary>Where the GPU speech libraries live once installed.</summary>
    public string SpeechDirectoryFor(CudaFlavour flavour) =>
        Path.Combine(_root, flavour.Id + "-speech");

    /// <summary>True when every library GPU speech-to-text needs is present.</summary>
    public bool IsSpeechInstalled(CudaFlavour flavour)
    {
        var directory = SpeechDirectoryFor(flavour);
        return flavour.SpeechLibraries.Count > 0
               && flavour.SpeechLibraries.All(name => IsPresent(Path.Combine(directory, name)));
    }

    /// <summary>
    /// Downloads sherpa-onnx's CUDA build and cuDNN, which ONNX Runtime needs for the
    /// full-precision model's convolutions. Only called for cards with VRAM to spare.
    /// </summary>
    public async Task InstallSpeechAsync(
        CudaFlavour flavour,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(flavour);

        var directory = SpeechDirectoryFor(flavour);
        Directory.CreateDirectory(directory);

        await InstallPackagesAsync(flavour.SpeechRuntime, directory, flavour.Id + " speech",
            flavour.SpeechBytes, progress, cancellationToken).ConfigureAwait(false);

        var missing = flavour.SpeechLibraries
            .Where(name => !IsPresent(Path.Combine(directory, name)))
            .ToArray();

        if (missing.Length > 0)
        {
            throw new ModelDownloadException(
                $"The {flavour.Id} speech download finished but {string.Join(", ", missing)} " +
                "did not end up in place.");
        }

        _log.Info($"{flavour.Id} GPU speech runtime installed to {directory}.");
    }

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

        await InstallPackagesAsync(flavour.AllPackages, directory, flavour.Id,
            flavour.TotalBytes, progress, cancellationToken).ConfigureAwait(false);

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
    /// Downloads and unpacks a set of pinned packages into one folder, reporting progress
    /// against the whole job so a single bar covers them all.
    /// </summary>
    private async Task InstallPackagesAsync(
        IReadOnlyList<CudaPackage> packages,
        string directory,
        string groupId,
        long totalBytes,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var downloader = new FileDownloader(_http, _log);
        var received = 0L;

        foreach (var package in packages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (package.Libraries.All(name => IsPresent(Path.Combine(directory, name))))
            {
                received += package.Bytes;
                progress?.Report(new DownloadProgress(groupId, package.DisplayName, received, totalBytes));
                continue;
            }

            var archive = Path.Combine(directory, $"{Sanitise(package.DisplayName)}.archive");
            var alreadyDone = received;

            await downloader.DownloadAsync(
                package.Url, archive, package.Bytes, package.Sha256, package.DisplayName,
                new Progress<DownloadProgress>(update => progress?.Report(
                    new DownloadProgress(groupId, package.DisplayName,
                        alreadyDone + update.BytesReceived, totalBytes))),
                groupId,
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
            progress?.Report(new DownloadProgress(groupId, package.DisplayName, received, totalBytes));
        }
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
        // sherpa-onnx publishes its CUDA build as .tar.bz2, which .NET cannot read: it has
        // gzip, deflate and brotli but no bzip2. Rather than take a dependency for one
        // archive, this shells out to the tar that ships with Windows 10 1809 and later -
        // the same floor this app already targets.
        if (package.Url.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase))
        {
            ExtractTarBz2(archivePath, directory, package);
            return;
        }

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

    private void ExtractTarBz2(string archivePath, string directory, CudaPackage package)
    {
        var staging = Path.Combine(directory, "unpack");
        Directory.CreateDirectory(staging);

        try
        {
            var tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
            var startInfo = new System.Diagnostics.ProcessStartInfo(tar)
            {
                // -C keeps everything inside the staging folder.
                ArgumentList = { "-xf", archivePath, "-C", staging },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };

            using var process = System.Diagnostics.Process.Start(startInfo)
                ?? throw new ModelDownloadException($"Could not run {tar} to unpack {package.DisplayName}.");

            var error = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(TimeSpan.FromMinutes(10)) || process.ExitCode != 0)
            {
                throw new ModelDownloadException(
                    $"Unpacking {package.DisplayName} failed: {error.Trim()}");
            }

            // Take only the libraries asked for, by leaf name: archive paths are not trusted.
            foreach (var wanted in package.Libraries)
            {
                var found = Directory
                    .EnumerateFiles(staging, wanted, SearchOption.AllDirectories)
                    .FirstOrDefault()
                    ?? throw new ModelDownloadException($"{package.DisplayName} is missing {wanted}.");

                File.Copy(found, Path.Combine(directory, wanted), overwrite: true);
                _log.Info($"Extracted {wanted} ({new FileInfo(found).Length:N0} bytes).");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(staging, recursive: true);
            }
            catch (IOException)
            {
            }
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
