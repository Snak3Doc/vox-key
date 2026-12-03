using System.Text;
using VoxKey.Core.Logging;

namespace VoxKey.Core.Gpu;

/// <summary>
/// Startup GPU gate (spec §6.9, §3.21). Reads device 0's name, VRAM and the driver's CUDA
/// version through NVML, which needs no CUDA runtime of its own.
/// </summary>
public sealed class GpuService
{
    /// <summary>The driver must support CUDA 12 (NVML packs this as major*1000 + minor*10).</summary>
    public const int MinimumCudaDriverVersion = 12_000;

    /// <summary>"6 GB" in the spec, measured as 5,800 MiB of reported total memory.</summary>
    public const long LlmVramThresholdMiB = 5_800;

    private readonly IAppLog _log;

    public GpuService(IAppLog? log = null) => _log = log ?? NullLog.Instance;

    public GpuDetectionResult Detect()
    {
        int init;
        try
        {
            init = Nvml.Init();
        }
        catch (DllNotFoundException ex)
        {
            _log.Warn($"nvml.dll not found: {ex.Message}");
            return new GpuDetectionResult(GpuFailure.NoNvidiaDriver, null, "nvml.dll was not found.");
        }
        catch (EntryPointNotFoundException ex)
        {
            _log.Warn($"nvml.dll is too old: {ex.Message}");
            return new GpuDetectionResult(GpuFailure.NoNvidiaDriver, null, "nvml.dll is too old for this app.");
        }
        catch (BadImageFormatException ex)
        {
            _log.Warn($"nvml.dll could not be loaded: {ex.Message}");
            return new GpuDetectionResult(GpuFailure.NoNvidiaDriver, null, "nvml.dll could not be loaded.");
        }

        if (init != Nvml.Success)
        {
            _log.Warn($"nvmlInit returned {init}.");
            return new GpuDetectionResult(GpuFailure.NoNvidiaDriver, null, $"NVML init failed (code {init}).");
        }

        try
        {
            if (Nvml.GetDeviceCount(out var count) != Nvml.Success || count == 0)
            {
                return new GpuDetectionResult(GpuFailure.NoDevice, null, "NVML reported no NVIDIA devices.");
            }

            if (Nvml.GetDeviceHandle(0, out var device) != Nvml.Success)
            {
                return new GpuDetectionResult(GpuFailure.QueryFailed, null, "Could not open NVIDIA device 0.");
            }

            var name = ReadString((buffer, length) => Nvml.GetDeviceName(device, buffer, length), 96) ?? "NVIDIA GPU";
            var driverVersion = ReadString(Nvml.GetDriverVersion, 96) ?? "unknown";

            long totalMiB = 0;
            if (Nvml.GetMemoryInfo(device, out var memory) == Nvml.Success)
            {
                totalMiB = (long)(memory.Total / (1024 * 1024));
            }

            var cuda = 0;
            if (Nvml.GetCudaDriverVersion(out var cudaVersion) == Nvml.Success)
            {
                cuda = cudaVersion;
            }

            var major = 0;
            var minor = 0;
            if (Nvml.GetComputeCapability(device, out var capMajor, out var capMinor) == Nvml.Success)
            {
                major = capMajor;
                minor = capMinor;
            }

            var info = new GpuInfo(name, totalMiB, cuda, driverVersion, (int)count, major, minor);
            _log.Info($"GPU: {info} (devices: {count}, driver {driverVersion})");

            if (cuda > 0 && cuda < MinimumCudaDriverVersion)
            {
                return new GpuDetectionResult(GpuFailure.CudaTooOld, info,
                    $"The driver supports CUDA {info.CudaDriverVersionText}; VoxKey needs CUDA 12 or newer.");
            }

            return new GpuDetectionResult(GpuFailure.None, info, null);
        }
        finally
        {
            Nvml.Shutdown();
        }
    }

    /// <summary>
    /// Live VRAM usage for device 0, in MiB. Used by the spike to check that both models fit
    /// alongside each other (spec §10 step 3). Returns false if NVML will not answer.
    /// </summary>
    public bool TryGetMemoryUsage(out long usedMiB, out long totalMiB)
    {
        usedMiB = 0;
        totalMiB = 0;

        try
        {
            if (Nvml.Init() != Nvml.Success)
            {
                return false;
            }
        }
        catch (DllNotFoundException)
        {
            return false;
        }

        try
        {
            if (Nvml.GetDeviceHandle(0, out var device) != Nvml.Success ||
                Nvml.GetMemoryInfo(device, out var memory) != Nvml.Success)
            {
                return false;
            }

            usedMiB = (long)(memory.Used / (1024 * 1024));
            totalMiB = (long)(memory.Total / (1024 * 1024));
            return true;
        }
        finally
        {
            Nvml.Shutdown();
        }
    }

    private delegate int StringQuery(Span<byte> buffer, uint length);

    private static string? ReadString(StringQuery query, int capacity)
    {
        Span<byte> buffer = stackalloc byte[capacity];
        if (query(buffer, (uint)capacity) != Nvml.Success)
        {
            return null;
        }

        var end = buffer.IndexOf((byte)0);
        var text = Encoding.UTF8.GetString(buffer[..(end < 0 ? capacity : end)]);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
