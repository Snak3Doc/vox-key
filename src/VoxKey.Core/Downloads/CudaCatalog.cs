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
    IReadOnlyList<CudaPackage> Runtime,
    IReadOnlyList<CudaPackage> SpeechRuntime)
{
    /// <summary>
    /// What speech-to-text needs on top of the LLM backend: sherpa-onnx's CUDA build and
    /// cuDNN, which ONNX Runtime needs for the fp32 model's convolutions. Only downloaded on
    /// a card with room to spare (see <see cref="CudaCatalog.SupportsGpuSpeech"/>).
    /// </summary>
    public long SpeechBytes => SpeechRuntime.Sum(package => package.Bytes);

    public IReadOnlyList<string> SpeechLibraries =>
        [.. SpeechRuntime.SelectMany(package => package.Libraries)];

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
        ],
        [
            new CudaPackage(
                "sherpa-onnx CUDA 13 build",
                "https://github.com/k2-fsa/sherpa-onnx/releases/download/v2.0.1/" +
                "sherpa-onnx-v2.0.1-cuda-13.x-cudnn-9.x-onnxruntime1.28.2-win-x64-cuda.tar.bz2",
                "206f56c80cca702ca564fb21e48462f4210a13f941de32c336a4c6debb1e9efb",
                480_541_871,
                [
                    "sherpa-onnx-c-api.dll", "sherpa-onnx-cxx-api.dll",
                    "onnxruntime.dll", "onnxruntime_providers_cuda.dll",
                    "onnxruntime_providers_shared.dll",
                ]),
            new CudaPackage(
                "NVIDIA cuDNN",
                "https://files.pythonhosted.org/packages/48/9c/26e6bdd31c97c389aa565b49c916be0dec17dd61dad6cd33fee286d1b946/" +
                "nvidia_cudnn_cu13-9.28.1.4-py3-none-win_amd64.whl",
                "73d874c6bd8a1c75ca040228f77c4e163efe9bab3b65bd85914e2b7334ac68ee",
                407_060_000,
                [
                    "cudnn64_9.dll", "cudnn_graph64_9.dll", "cudnn_engines_precompiled64_9.dll",
                    "cudnn_engines_runtime_compiled64_9.dll", "cudnn_heuristic64_9.dll",
                    "cudnn_ops64_9.dll", "cudnn_adv64_9.dll", "cudnn_cnn64_9.dll",
                ]),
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
        ],
        [
            new CudaPackage(
                "sherpa-onnx CUDA 12 build",
                "https://github.com/k2-fsa/sherpa-onnx/releases/download/v2.0.1/" +
                "sherpa-onnx-v2.0.1-cuda-12.x-cudnn-9.x-onnxruntime1.28.2-win-x64-cuda.tar.bz2",
                "cd983fa95431a8a08555b15005e1effd0b771f161d30f7f3bd52d518da48f6b6",
                597_231_017,
                [
                    "sherpa-onnx-c-api.dll", "sherpa-onnx-cxx-api.dll",
                    "onnxruntime.dll", "onnxruntime_providers_cuda.dll",
                    "onnxruntime_providers_shared.dll",
                ]),
            new CudaPackage(
                "NVIDIA cuDNN",
                "https://files.pythonhosted.org/packages/6f/5c/f77147ce7e27a4e9087fb34b0539ff085c68e7093e96ee85576fe31fe064/" +
                "nvidia_cudnn_cu12-9.9.0.52-py3-none-win_amd64.whl",
                "d53036b7edad1a85b5d59580defc91e30326746fde21ffc701eb8b4d4695eca1",
                767_785_830,
                [
                    "cudnn64_9.dll", "cudnn_graph64_9.dll", "cudnn_engines_precompiled64_9.dll",
                    "cudnn_engines_runtime_compiled64_9.dll", "cudnn_heuristic64_9.dll",
                    "cudnn_ops64_9.dll", "cudnn_adv64_9.dll", "cudnn_cnn64_9.dll",
                ]),
        ]);

    public static IReadOnlyList<CudaFlavour> All { get; } = [Cuda13, Cuda12];

    /// <summary>
    /// How much VRAM a card needs before speech-to-text is worth putting on the GPU too.
    ///
    /// Measured on this project's hardware: the fp32 speech model takes 3,375 MiB and the
    /// cleanup model 2,701 MiB, so both together are about 6.1 GB. Running them with 15 MiB
    /// to spare was tried and was a disaster — cleanup collapsed from 500 ms to 4,900 ms — so
    /// this leaves roughly 4 GB of room rather than finding out where the cliff actually is.
    /// A card under this keeps speech on the CPU, which costs about 170 ms a dictation.
    /// </summary>
    public const long GpuSpeechVramThresholdMiB = 10_240;

    /// <summary>
    /// True when a GPU speech runtime exists for this card's architecture at all, whatever
    /// its VRAM. Separate from <see cref="SupportsGpuSpeech(GpuInfo?)"/> because the VRAM
    /// gate is a judgement call a user can override, while this is a hard capability.
    /// </summary>
    public static bool CanRunGpuSpeech(GpuInfo? gpu) =>
        SelectFor(gpu) is { SpeechRuntime.Count: > 0 };

    /// <summary>
    /// True when this card has room for the speech model on the GPU alongside the cleanup
    /// model, and a CUDA build exists for its architecture.
    /// </summary>
    public static bool SupportsGpuSpeech(GpuInfo? gpu) =>
        CanRunGpuSpeech(gpu) && gpu!.TotalMemoryMiB >= GpuSpeechVramThresholdMiB;

    /// <summary>
    /// Whether to put speech on the GPU. <paramref name="preference"/> is the user's explicit
    /// choice and overrides the VRAM gate in either direction — on for a card judged too
    /// small, off for one with room whose VRAM is wanted elsewhere — while null leaves the
    /// gate to decide. No preference can conjure a runtime for an architecture that has none,
    /// so a Kepler card stays on the CPU however the setting is left.
    /// </summary>
    public static bool ShouldUseGpuSpeech(GpuInfo? gpu, bool? preference) => preference switch
    {
        true => CanRunGpuSpeech(gpu),
        false => false,
        null => SupportsGpuSpeech(gpu),
    };

    /// <summary>VRAM the full-precision speech model took at load, measured (docs/MODELS.md).</summary>
    public const long Fp32SpeechVramMiB = 3_375;

    /// <summary>VRAM the Qwen3.5 4B Q4_K_M cleanup model took at load, measured.</summary>
    public const long CleanupVramMiB = 2_701;

    /// <summary>
    /// What is left on the card once both models are resident, from this project's measured
    /// load footprints. An estimate, and an optimistic one: every figure behind it was taken
    /// at load, and ONNX Runtime's allocator grows during a decode.
    /// </summary>
    public static long ProjectedHeadroomMiB(GpuInfo? gpu, bool includeCleanup) =>
        gpu is null
            ? 0
            : gpu.TotalMemoryMiB - Fp32SpeechVramMiB - (includeCleanup ? CleanupVramMiB : 0);

    /// <summary>
    /// How promising GPU speech looks on this card. The 10 GB gate is one number for a
    /// judgement with more shape than that: a 6 GB card was measured failing badly, while an
    /// 8 GB card has more room than the one configuration measured working. Both sit under
    /// the gate, and telling them the same thing serves neither.
    /// </summary>
    public static GpuSpeechOutlook OutlookFor(GpuInfo? gpu, bool includeCleanup)
    {
        if (!CanRunGpuSpeech(gpu))
        {
            return GpuSpeechOutlook.NotPossible;
        }

        if (SupportsGpuSpeech(gpu))
        {
            return GpuSpeechOutlook.Automatic;
        }

        return ProjectedHeadroomMiB(gpu, includeCleanup) switch
        {
            // Measured: 15 MiB spare took cleanup from 0.5 s to 4.9 s.
            < 500 => GpuSpeechOutlook.Discouraged,

            // The one configuration measured near here (1,115 MiB spare) was fine, but one
            // data point is not a finding.
            < 1_500 => GpuSpeechOutlook.Uncertain,

            // More room than anything measured working. An 8 GB card lands here.
            _ => GpuSpeechOutlook.Promising,
        };
    }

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
