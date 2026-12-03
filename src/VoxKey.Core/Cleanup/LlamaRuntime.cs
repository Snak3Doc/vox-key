using LLama.Native;
using VoxKey.Core.Logging;

namespace VoxKey.Core.Cleanup;

/// <summary>
/// One-time llama.cpp native-library setup.
///
/// LLamaSharp picks a backend by probing, and without being told otherwise it settles on a
/// CPU build even when a CUDA backend is sitting in the output folder — which costs about ten
/// seconds per dictation instead of a fraction of one. Asking for CUDA explicitly, and
/// routing llama.cpp's own log through ours, is what makes that visible rather than silent.
///
/// Must run before anything touches the native library.
/// </summary>
public static class LlamaRuntime
{
    private static readonly Lock Gate = new();
    private static bool _configured;

    /// <summary>Backend folder VoxKey pointed llama.cpp at, e.g. "cuda13". Null when it chose for itself.</summary>
    public static string? SelectedBackend { get; private set; }

    /// <summary>True once the native library has actually been loaded by LLamaSharp.</summary>
    public static bool Loaded => NativeLibraryConfig.LLama.LibraryHasLoaded;

    /// <summary>
    /// Asks for the CUDA backend, with a CPU fallback so a machine without the CUDA runtime
    /// still works (slowly). Safe to call repeatedly; only the first call does anything.
    /// </summary>
    /// <param name="verbose">Log llama.cpp's own chatter too, which the spike wants.</param>
    public static void Configure(IAppLog? log = null, bool verbose = false, string? cudaDirectory = null)
    {
        log ??= NullLog.Instance;

        lock (Gate)
        {
            if (_configured)
            {
                return;
            }

            _configured = true;

            if (NativeLibraryConfig.LLama.LibraryHasLoaded)
            {
                log.Warn("llama.cpp was already loaded before VoxKey could choose a backend.");
                return;
            }

            try
            {
                NativeLibraryConfig.All
                    .WithCuda(true)
                    .WithAutoFallback(true)
                    .WithLogCallback((level, message) => Forward(log, level, message, verbose));

                // LLamaSharp decides for itself whether CUDA is available, and on a machine
                // with only the NVIDIA driver (no CUDA toolkit, so no CUDA_PATH) it decides
                // no — then never even looks in the CUDA backend folder. Naming the library
                // outright skips that guess. The absolute path also makes Windows resolve
                // ggml-cuda.dll and cuBLAS from the same folder.
                if (FindCudaBackend(cudaDirectory) is { } cuda)
                {
                    NativeLibraryConfig.All.WithLibrary(cuda.Llama, cuda.Mtmd);
                    SelectedBackend = Path.GetFileName(Path.GetDirectoryName(cuda.Llama));
                    log.Info($"Pointing llama.cpp at the {SelectedBackend} backend directly.");
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
            {
                log.Warn($"Could not configure the llama.cpp backend: {ex.Message}");
            }
        }
    }

    private static void Forward(IAppLog log, LLamaLogLevel level, string message, bool verbose)
    {
        var text = message.TrimEnd();
        if (text.Length == 0)
        {
            return;
        }

        switch (level)
        {
            case LLamaLogLevel.Error:
                log.Error($"llama.cpp: {text}");
                break;
            case LLamaLogLevel.Warning:
                log.Warn($"llama.cpp: {text}");
                break;
            default:
                // llama.cpp is extremely chatty at info level; only the lines that explain
                // which backend was chosen are worth a daily log file.
                if (verbose || IsBackendNews(text))
                {
                    log.Info($"llama.cpp: {text}");
                }

                break;
        }
    }

    /// <summary>
    /// Looks for a CUDA build of llama.cpp in the backend folders LLamaSharp's NuGet packages
    /// lay down, newest CUDA first. Returns null when only CPU builds are present.
    /// </summary>
    private static (string Llama, string? Mtmd)? FindCudaBackend(string? downloaded)
    {
        // The downloaded folder for this card's CUDA generation comes first; the build output
        // is the fallback, which is how a developer machine has it.
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(downloaded))
        {
            candidates.Add(downloaded);
        }

        var root = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native");
        candidates.AddRange(new[] { "cuda13", "cuda12" }.Select(name => Path.Combine(root, name)));

        foreach (var directory in candidates)
        {
            var llama = Path.Combine(directory, "llama.dll");


            // ggml-cuda.dll is the part that actually needs cuBLAS; without it there is no
            // point selecting this folder.
            if (!File.Exists(llama) || !File.Exists(Path.Combine(directory, "ggml-cuda.dll")))
            {
                continue;
            }

            var mtmd = Path.Combine(directory, "mtmd.dll");
            return (llama, File.Exists(mtmd) ? mtmd : null);
        }

        return null;
    }

    /// <summary>
    /// The handful of llama.cpp lines that say which device it chose. Matching loosely on
    /// "cuda" is tempting and wrong: it also catches "CUDA Graph id 66 reused", which llama.cpp
    /// emits per token and which would bury a day's log in minutes.
    /// </summary>
    private static readonly string[] BackendNewsPrefixes =
    [
        "ggml_cuda_init",
        "llama_prepare_model_devices",
        "load_tensors: offloaded",
        "Loading library",
        "Got relative library path",
        "Failed Loading",
        "Failed loading dependency",
    ];

    private static bool IsBackendNews(string text) =>
        BackendNewsPrefixes.Any(prefix => text.StartsWith(prefix, StringComparison.Ordinal));
}
