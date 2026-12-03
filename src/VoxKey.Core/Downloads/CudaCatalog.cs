using VoxKey.Core.Gpu;

namespace VoxKey.Core.Downloads;

/// <summary>One pinned archive, and the files VoxKey wants out of it.</summary>
public sealed record CudaPackage(
    string DisplayName,
    string Url,
    string Sha256,
    long Bytes,
    IReadOnlyList<string> Libraries);

/// <summary>
/// A CUDA generation, the cards it can drive, and everything needed to run llama.cpp on it.
/// </summary>
public sealed record CudaFlavour(
    string Id,
    int MinimumComputeCapability,
    CudaPackage Backend,
    IReadOnlyList<CudaPackage> Runtime)
{
    /// <summary>Everything that must be fetched, backend first.</summary>
    public IReadOnlyList<CudaPackage> AllPackages => [Backend, .. Runtime];

    public long TotalBytes => AllPackages.Sum(package => package.Bytes);

    /// <summary>Every library that must end up in the flavour's folder.</summary>
    public IReadOnlyList<string> AllLibraries =>
        [.. AllPackages.SelectMany(package => package.Libraries)];
}

/// <summary>
/// Which CUDA build a given card needs.
///
/// CUDA 13 dropped every architecture below compute capability 7.5 — Maxwell, Pascal and
/// Volta — and NVIDIA's own libraries followed, so a GTX 1080 Ti cannot use the CUDA 13
/// backend at any driver version. Those cards need CUDA 12, whose backend is four times the
/// size. Shipping both would mean bundling 670 MB, so VoxKey ships neither and downloads the
/// one the card can actually use (spec §10 step 27, decision 33).
/// </summary>
public static class CudaCatalog
{
    /// <summary>Below this, CUDA 13 will not drive the card at all.</summary>
    public const int Cuda13MinimumComputeCapability = 75;

    /// <summary>Below this, neither backend helps and cleanup stays on the CPU.</summary>
    public const int Cuda12MinimumComputeCapability = 50;

    private const string NuGet = "https://api.nuget.org/v3-flatcontainer";
    private const string LlamaSharpVersion = "0.30.0";

    /// <summary>Turing and newer. Smaller backend, and the CUDA runtime is linked statically.</summary>
    public static CudaFlavour Cuda13 { get; } = new(
        "cuda13",
        Cuda13MinimumComputeCapability,
        new CudaPackage(
            "llama.cpp CUDA 13 backend",
            $"{NuGet}/llamasharp.backend.cuda13.windows/{LlamaSharpVersion}/llamasharp.backend.cuda13.windows.{LlamaSharpVersion}.nupkg",
            "8be9c2b0d36bc2876f912b1122c74d6d0614d5f0c3bf1d05fb657f8dbbd49af8",
            129_326_851,
            ["ggml-base.dll", "ggml-cuda.dll", "ggml.dll", "llama.dll", "mtmd.dll"]),
        [
            new CudaPackage(
                "NVIDIA cuBLAS",
                "https://files.pythonhosted.org/packages/a3/df/f1246959833e2c437db8be3e5b477f66b87f8817821ed40de6c7561c9a36/" +
                "nvidia_cublas-13.8.0.4-py3-none-win_amd64.whl",
                "8c5494423bb8a46822cb6b0cb95d7fa4be2d7b96a31155dff083839ec8297910",
                423_266_897,
                ["cublas64_13.dll", "cublasLt64_13.dll"]),
        ]);

    /// <summary>
    /// Maxwell through Volta, and anything newer too. Its ggml-cuda.dll is 512 MB because it
    /// carries kernels for far more architectures, and unlike CUDA 13 it needs the CUDA
    /// runtime shipped alongside.
    /// </summary>
    public static CudaFlavour Cuda12 { get; } = new(
        "cuda12",
        Cuda12MinimumComputeCapability,
        new CudaPackage(
            "llama.cpp CUDA 12 backend",
            $"{NuGet}/llamasharp.backend.cuda12.windows/{LlamaSharpVersion}/llamasharp.backend.cuda12.windows.{LlamaSharpVersion}.nupkg",
            "e5d9448b03ed4cee92a581d2371f8d6ac0990b93bd6cc7681b2d77306a6fd48a",
            238_752_959,
            ["ggml-base.dll", "ggml-cuda.dll", "ggml.dll", "llama.dll", "mtmd.dll"]),
        [
            new CudaPackage(
                "NVIDIA cuBLAS",
                "https://files.pythonhosted.org/packages/20/e2/fc9a0e985249d873150276d5afb02e39a66817fedbf1a385724393e505ed/" +
                "nvidia_cublas_cu12-12.9.2.10-py3-none-win_amd64.whl",
                "623f43027d40d44ceadf0043f002bd25cf353e8f13ce90b9a87057019f560661",
                553_143_091,
                ["cublas64_12.dll", "cublasLt64_12.dll"]),
            new CudaPackage(
                "NVIDIA CUDA runtime",
                "https://files.pythonhosted.org/packages/59/df/e7c3a360be4f7b93cee39271b792669baeb3846c58a4df6dfcf187a7ffab/" +
                "nvidia_cuda_runtime_cu12-12.9.79-py3-none-win_amd64.whl",
                "8e018af8fa02363876860388bd10ccb89eb9ab8fb0aa749aaf58430a9f7c4891",
                3_591_604,
                ["cudart64_12.dll"]),
        ]);

    public static IReadOnlyList<CudaFlavour> All { get; } = [Cuda13, Cuda12];

    /// <summary>
    /// The newest flavour the card can run, or null when it cannot run either and AI cleanup
    /// must stay on the CPU.
    /// </summary>
    public static CudaFlavour? SelectFor(GpuInfo? gpu)
    {
        if (gpu is null || gpu.ComputeCapability <= 0)
        {
            return null;
        }

        return All.FirstOrDefault(flavour => gpu.ComputeCapability >= flavour.MinimumComputeCapability);
    }

    /// <summary>Why a card got nothing, for the log and the Settings footer.</summary>
    public static string ExplainUnsupported(GpuInfo? gpu) => gpu switch
    {
        null => "No NVIDIA GPU was detected.",
        { ComputeCapability: <= 0 } => "The GPU's architecture could not be read.",
        _ => $"{gpu.Name} is compute capability {gpu.ComputeCapabilityText}; " +
             $"llama.cpp needs {Cuda12MinimumComputeCapability / 10}.{Cuda12MinimumComputeCapability % 10} or newer.",
    };
}
