namespace VoxKey.Core.Gpu;

/// <summary>What NVML told us about CUDA device 0 (spec §6.9: v1 always uses device 0).</summary>
public sealed record GpuInfo(
    string Name,
    long TotalMemoryMiB,
    int CudaDriverVersion,
    string DriverVersion,
    int DeviceCount,
    int ComputeCapabilityMajor = 0,
    int ComputeCapabilityMinor = 0)
{
    /// <summary>
    /// The card's architecture, as "7.5". This decides which CUDA toolchain can drive it at
    /// all: CUDA 13 dropped everything below 7.5, so Maxwell, Pascal and Volta need CUDA 12.
    /// </summary>
    public string ComputeCapabilityText => ComputeCapabilityMajor > 0
        ? $"{ComputeCapabilityMajor}.{ComputeCapabilityMinor}"
        : "unknown";

    /// <summary>Compute capability as a comparable number, e.g. 7.5 → 75. Zero when unknown.</summary>
    public int ComputeCapability => (ComputeCapabilityMajor * 10) + ComputeCapabilityMinor;

    /// <summary>"12.8" style rendering of the packed NVML CUDA version.</summary>
    public string CudaDriverVersionText =>
        CudaDriverVersion > 0
            ? $"{CudaDriverVersion / 1000}.{CudaDriverVersion % 1000 / 10}"
            : "unknown";

    public string VramText => $"{TotalMemoryMiB / 1024.0:0.#} GB";

    public override string ToString() =>
        $"{Name} · {VramText} · CUDA {CudaDriverVersionText} · compute {ComputeCapabilityText}";
}

/// <summary>Why the GPU check failed, so the startup dialog can say something useful.</summary>
public enum GpuFailure
{
    None,

    /// <summary>nvml.dll could not be loaded or initialised — almost certainly no NVIDIA driver.</summary>
    NoNvidiaDriver,

    /// <summary>The driver is there but reports no devices.</summary>
    NoDevice,

    /// <summary>The driver is older than CUDA 12.</summary>
    CudaTooOld,

    /// <summary>NVML loaded but a query failed unexpectedly.</summary>
    QueryFailed,
}

public sealed record GpuDetectionResult(GpuFailure Failure, GpuInfo? Info, string? Detail)
{
    public bool IsUsable => Failure == GpuFailure.None && Info is not null;

    /// <summary>
    /// LLM cleanup needs ~6 GB. The spec's threshold is 5,800 MiB, to allow for the gap between
    /// a card's nominal size and what NVML reports (spec §2).
    /// </summary>
    public bool SupportsLlmCleanup => Info is not null && Info.TotalMemoryMiB >= GpuService.LlmVramThresholdMiB;
}
