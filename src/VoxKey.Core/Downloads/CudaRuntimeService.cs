using System.IO.Compression;
using VoxKey.Core.Logging;

namespace VoxKey.Core.Downloads;

/// <summary>
/// Fetches the cuBLAS libraries llama.cpp needs to run the cleanup model on the GPU.
///
/// Nothing in the chain redistributes them: LLamaSharp ships <c>ggml-cuda.dll</c> but not the
/// CUDA runtime it links against, and an NVIDIA driver provides only <c>nvcuda.dll</c>.
/// Without them llama.cpp falls back to the CPU silently, at roughly ten seconds a dictation
/// instead of half a second.
///
/// They are downloaded on first run rather than bundled, which keeps the installer small
/// enough to share and means a machine that cannot use them never fetches half a gigabyte it
/// has no use for.
/// </summary>
public sealed class CudaRuntimeService
{
    /// <summary>NVIDIA's own redistributable package for CUDA 13, pinned.</summary>
    public const string PackageUrl =
        "https://files.pythonhosted.org/packages/a3/df/f1246959833e2c437db8be3e5b477f66b87f8817821ed40de6c7561c9a36/" +
        "nvidia_cublas-13.8.0.4-py3-none-win_amd64.whl";

    public const string PackageSha256 = "8c5494423bb8a46822cb6b0cb95d7fa4be2d7b96a31155dff083839ec8297910";

    public const long PackageBytes = 423_266_897;

    /// <summary>What llama.cpp's CUDA backend actually imports.</summary>
    public static readonly string[] RequiredLibraries = ["cublas64_13.dll", "cublasLt64_13.dll"];

    public const string DisplayName = "NVIDIA cuBLAS (GPU acceleration for AI cleanup)";

    private readonly string _directory;
    private readonly IAppLog _log;
    private readonly HttpClient _http;

    public CudaRuntimeService(string? directory = null, HttpClient? http = null, IAppLog? log = null)
    {
        _directory = directory ?? Path.Combine(AppPaths.LocalData, "runtime", "cuda13");
        _log = log ?? NullLog.Instance;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
    }

    /// <summary>Where the libraries live once installed. Added to the DLL search path at startup.</summary>
    public string Directory => _directory;

    /// <summary>
    /// True when the libraries are available, either downloaded here or already sitting beside
    /// the CUDA backend in the build output, which is how a developer machine has them.
    /// </summary>
    public bool IsInstalled => InstalledIn(_directory) || InstalledIn(BackendDirectory);

    /// <summary>Where a build drops them, via the CompleteCudaBackend MSBuild target.</summary>
    public static string BackendDirectory =>
        Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", "cuda13");

    /// <summary>
    /// Downloads NVIDIA's package and extracts just the two libraries. The package itself is
    /// deleted afterwards: it is 404 MB and nothing else in it is wanted.
    /// </summary>
    public async Task InstallAsync(
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (IsInstalled)
        {
            progress?.Report(new DownloadProgress(DisplayName, "cuBLAS", PackageBytes, PackageBytes));
            return;
        }

        System.IO.Directory.CreateDirectory(_directory);
        var archive = Path.Combine(_directory, "cublas-package.zip");

        await new FileDownloader(_http, _log)
            .DownloadAsync(PackageUrl, archive, PackageBytes, PackageSha256,
                "cuBLAS", progress, DisplayName, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            Extract(archive);
        }
        finally
        {
            TryDelete(archive);
        }

        if (!InstalledIn(_directory))
        {
            throw new ModelDownloadException(
                "The cuBLAS package did not contain the expected libraries.");
        }

        _log.Info($"cuBLAS installed to {_directory}.");
    }

    private void Extract(string archivePath)
    {
        using var zip = ZipFile.OpenRead(archivePath);

        foreach (var wanted in RequiredLibraries)
        {
            // Match on the leaf name only: paths inside an archive are never trusted.
            var entry = zip.Entries.FirstOrDefault(e =>
                string.Equals(Path.GetFileName(e.FullName), wanted, StringComparison.OrdinalIgnoreCase))
                ?? throw new ModelDownloadException($"The cuBLAS package is missing {wanted}.");

            var target = Path.Combine(_directory, wanted);
            entry.ExtractToFile(target, overwrite: true);
            _log.Info($"Extracted {wanted} ({entry.Length:N0} bytes).");
        }
    }

    private static bool InstalledIn(string directory) =>
        RequiredLibraries.All(name =>
        {
            var path = Path.Combine(directory, name);
            return File.Exists(path) && new FileInfo(path).Length > 0;
        });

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
