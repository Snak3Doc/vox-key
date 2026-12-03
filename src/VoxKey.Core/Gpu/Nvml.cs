using System.Runtime.InteropServices;

namespace VoxKey.Core.Gpu;

/// <summary>
/// The handful of NVML entry points VoxKey needs. nvml.dll ships with the NVIDIA driver, so
/// its absence is itself the answer to "is there an NVIDIA GPU?" (spec §6.9).
/// </summary>
internal static partial class Nvml
{
    private const string Library = "nvml";

    internal const int Success = 0;

    /// <summary>Legacy driver location, used if nvml.dll is not on the default search path.</summary>
    private static readonly string LegacyPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "NVIDIA Corporation", "NVSMI", "nvml.dll");

    static Nvml()
    {
        NativeLibrary.SetDllImportResolver(typeof(Nvml).Assembly, Resolve);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryInfo
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [LibraryImport(Library, EntryPoint = "nvmlInit_v2")]
    internal static partial int Init();

    [LibraryImport(Library, EntryPoint = "nvmlShutdown")]
    internal static partial int Shutdown();

    [LibraryImport(Library, EntryPoint = "nvmlDeviceGetCount_v2")]
    internal static partial int GetDeviceCount(out uint count);

    [LibraryImport(Library, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    internal static partial int GetDeviceHandle(uint index, out nint device);

    [LibraryImport(Library, EntryPoint = "nvmlDeviceGetName")]
    internal static partial int GetDeviceName(nint device, Span<byte> name, uint length);

    [LibraryImport(Library, EntryPoint = "nvmlDeviceGetMemoryInfo")]
    internal static partial int GetMemoryInfo(nint device, out MemoryInfo memory);

    [LibraryImport(Library, EntryPoint = "nvmlSystemGetCudaDriverVersion_v2")]
    internal static partial int GetCudaDriverVersion(out int version);

    [LibraryImport(Library, EntryPoint = "nvmlDeviceGetCudaComputeCapability")]
    internal static partial int GetComputeCapability(nint device, out int major, out int minor);

    [LibraryImport(Library, EntryPoint = "nvmlSystemGetDriverVersion")]
    internal static partial int GetDriverVersion(Span<byte> version, uint length);

    private static nint Resolve(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? path)
    {
        if (libraryName != Library)
        {
            return nint.Zero;
        }

        if (NativeLibrary.TryLoad("nvml.dll", out var handle))
        {
            return handle;
        }

        if (File.Exists(LegacyPath) && NativeLibrary.TryLoad(LegacyPath, out handle))
        {
            return handle;
        }

        return nint.Zero;
    }
}
