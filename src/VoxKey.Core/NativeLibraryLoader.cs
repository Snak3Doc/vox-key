using System.Runtime.InteropServices;
using VoxKey.Core.Logging;

namespace VoxKey.Core;

/// <summary>
/// sherpa-onnx ships CPU natives on NuGet but publishes its CUDA build only as a release
/// archive, so VoxKey prefers a CUDA copy dropped next to the executable when one is there
/// (see docs/MODELS.md) and otherwise runs the CPU build — the fallback the spec already
/// agreed to in §12.
/// </summary>
public static partial class NativeLibraryLoader
{
    /// <summary>LOAD_LIBRARY_SEARCH_DEFAULT_DIRS — switches the process to the safe search order.</summary>
    private const uint LoadLibrarySearchDefaultDirs = 0x0000_1000;

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDefaultDllDirectories(uint directoryFlags);

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint AddDllDirectory(string newDirectory);

    private const string SherpaLibrary = "sherpa-onnx-c-api.dll";

    private static bool _safeSearchOrderSet;

    /// <summary>Folder, relative to the executable, where CUDA natives may be placed.</summary>
    public const string CudaFolderName = "native-cuda";

    /// <summary>True once CUDA natives have been loaded in preference to the CPU build.</summary>
    public static bool UsingCudaNatives { get; private set; }

    /// <summary>
    /// Makes a folder visible to libraries that are loaded later by plain file name — which is
    /// how ONNX Runtime and llama.cpp both reach cuBLAS. Used for the cuBLAS that
    /// <see cref="Downloads.CudaRuntimeService"/> downloads into the user's data folder,
    /// which is nowhere Windows would look by default.
    /// </summary>
    public static void AddSearchDirectory(string directory, IAppLog? log = null)
    {
        if (Directory.Exists(directory))
        {
            AddToProcessSearchPath(directory, log ?? NullLog.Instance);
        }
    }

    /// <summary>
    /// Loads the CUDA build if present. Must run before anything touches sherpa-onnx: Windows
    /// matches an already-loaded module by file name, so the later P/Invoke resolves to this
    /// one. An absolute path also makes Windows search the DLL's own folder for its
    /// dependencies (onnxruntime, cuDNN, cuBLAS).
    /// </summary>
    public static bool TryPreferCudaNatives(IAppLog? log = null) =>
        TryPreferCudaNativesIn(Path.Combine(AppContext.BaseDirectory, CudaFolderName), log);

    /// <summary>
    /// The same, for a folder chosen at runtime — used for the sherpa-onnx CUDA build that is
    /// downloaded per GPU architecture rather than shipped.
    /// </summary>
    public static bool TryPreferCudaNativesIn(string directory, IAppLog? log = null)
    {
        log ??= NullLog.Instance;

        var path = Path.Combine(directory, SherpaLibrary);

        if (!File.Exists(path))
        {
            log.Info("No CUDA natives found; sherpa-onnx will run on the CPU build.");
            return false;
        }

        try
        {
            // ONNX Runtime's CUDA provider loads cuDNN and friends later, by plain file name.
            // That search uses the process's DLL search order, which does NOT include the
            // folder the provider itself came from — so without this, cuDNN sitting right
            // next to it still fails with "LoadLibrary failed for cudnn64_9.dll, error 2".
            // NativeLibrary.Load's altered search path only covers that one module's own
            // static imports, not these later loads.
            AddToProcessSearchPath(directory, log);

            NativeLibrary.Load(path);
            UsingCudaNatives = true;
            log.Info($"Loaded CUDA natives from {CudaFolderName}.");
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            log.Error($"CUDA natives in {CudaFolderName} could not be loaded; falling back to the CPU build.", ex);
            return false;
        }
    }

    /// <summary>
    /// Adds a folder to the process-wide DLL search path, so libraries loaded later by plain
    /// name (ONNX Runtime does this for cuDNN, cuBLAS and the rest) can be found there.
    /// </summary>
    private static void AddToProcessSearchPath(string directory, IAppLog log)
    {
        try
        {
            // AddDllDirectory only takes effect once the process is on the safe search order,
            // and that switch is process-wide, so it is done once and the directories added
            // on top of it.
            if (!_safeSearchOrderSet)
            {
                if (!SetDefaultDllDirectories(LoadLibrarySearchDefaultDirs))
                {
                    log.Warn($"SetDefaultDllDirectories failed (Win32 error {Marshal.GetLastWin32Error()}).");
                    return;
                }

                _safeSearchOrderSet = true;
            }

            if (AddDllDirectory(directory) == nint.Zero)
            {
                log.Warn($"AddDllDirectory failed for {directory} (Win32 error {Marshal.GetLastWin32Error()}).");
            }
        }
        catch (EntryPointNotFoundException ex)
        {
            log.Warn($"This Windows build does not support the safe DLL search order: {ex.Message}");
        }
    }
}
