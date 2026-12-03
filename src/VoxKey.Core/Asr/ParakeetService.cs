using System.Diagnostics;
using SherpaOnnx;
using VoxKey.Core.Audio;
using VoxKey.Core.Downloads;
using VoxKey.Core.Gpu;
using VoxKey.Core.Logging;
using VoxKey.Core.Models;

namespace VoxKey.Core.Asr;

/// <summary>
/// NVIDIA Parakeet TDT 0.6B v2 through sherpa-onnx (spec §2, §6.2 step 1). One pass over the
/// whole utterance — no streaming, because the LLM needs the complete text anyway.
/// </summary>
public sealed class ParakeetService : IAsrEngine
{
    private const string CudaProvider = "cuda";
    private const string CpuProvider = "cpu";

    private readonly string _modelDirectory;
    private readonly IAppLog _log;
    private readonly bool _preferCuda;
    private readonly Lock _gate = new();

    private OfflineRecognizer? _recognizer;
    private bool _disposed;

    public ParakeetService(string? modelDirectory = null, bool preferCuda = true, IAppLog? log = null)
    {
        _modelDirectory = modelDirectory
                          ?? Path.Combine(AppPaths.ModelsDirectory, ModelCatalog.Parakeet.FolderName);
        _preferCuda = preferCuda;
        _log = log ?? NullLog.Instance;
    }

    /// <summary>
    /// Folder holding sherpa-onnx's CUDA build, when GPU speech has been installed. Set this
    /// and point the service at the full-precision model to run speech on the GPU.
    /// </summary>
    public string? CudaNativeDirectory { get; init; }

    /// <summary>
    /// True when the model's weights actually went into VRAM. Measured rather than assumed,
    /// because ONNX Runtime falls back to the CPU quietly.
    /// </summary>
    public bool RunningOnGpu { get; private set; }

    public ModelStatus Status { get; private set; } = ModelStatus.NotInstalled;

    public string Provider { get; private set; } = CpuProvider;

    public string ModelDirectory => _modelDirectory;

    /// <summary>True when an encoder, decoder, joiner and tokens file are all present.</summary>
    public bool FilesPresent => TryResolveFiles(out _);

    /// <summary>
    /// Finds the model's four files in the directory. The catalog's int8 names are tried
    /// first, then any matching export — the fp32 export calls them encoder.onnx rather than
    /// encoder.int8.onnx, and keeps its weights in a sibling encoder.weights file that ONNX
    /// Runtime resolves on its own.
    /// </summary>
    private bool TryResolveFiles(out (string Encoder, string Decoder, string Joiner, string Tokens) files)
    {
        files = default;

        var tokens = Path.Combine(_modelDirectory, ModelCatalog.TokensFileName);
        if (!Directory.Exists(_modelDirectory) || !File.Exists(tokens))
        {
            return false;
        }

        var encoder = PickOne("encoder");
        var decoder = PickOne("decoder");
        var joiner = PickOne("joiner");

        if (encoder is null || decoder is null || joiner is null)
        {
            return false;
        }

        files = (encoder, decoder, joiner, tokens);
        return true;

        string? PickOne(string role)
        {
            var exact = Path.Combine(_modelDirectory, $"{role}.int8.onnx");
            if (File.Exists(exact))
            {
                return exact;
            }

            // Order so a plain name wins over anything unexpected in the folder.
            return Directory.EnumerateFiles(_modelDirectory, $"{role}*.onnx")
                .OrderBy(path => Path.GetFileName(path).Length)
                .FirstOrDefault();
        }
    }

    public void Load()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_recognizer is not null)
            {
                return;
            }

            if (!FilesPresent)
            {
                Status = ModelStatus.NotInstalled;
                _log.Error($"Parakeet model files are missing from {_modelDirectory}.");
                return;
            }

            Status = ModelStatus.Loading;

            // A CUDA build dropped in for this service takes precedence over anything loaded
            // globally, and is what makes GPU speech possible at all.
            if (CudaNativeDirectory is not null)
            {
                NativeLibraryLoader.TryPreferCudaNativesIn(CudaNativeDirectory, _log);
            }

            // Only ask for CUDA when the CUDA natives are actually loaded. The CPU build of
            // sherpa-onnx accepts provider="cuda", prints "Fallback to cpu!" and carries on,
            // so asking regardless would have us reporting "cuda" while running on the CPU.
            var cudaPossible = _preferCuda && NativeLibraryLoader.UsingCudaNatives;

            if (!cudaPossible && _preferCuda)
            {
                _log.Info($"CUDA natives are not loaded, so Parakeet will use the CPU build " +
                          $"(drop them in {NativeLibraryLoader.CudaFolderName} to use the GPU).");
            }

            // The agreed fallback is the CPU build, which is still quick for a 0.6B
            // transducer on a short utterance (spec §12).
            if (cudaPossible && TryLoad(CudaProvider))
            {
                return;
            }

            if (TryLoad(CpuProvider))
            {
                return;
            }

            Status = ModelStatus.Error;
        }
    }

    public string Transcribe(float[] samples16kMono)
    {
        ArgumentNullException.ThrowIfNull(samples16kMono);

        if (samples16kMono.Length == 0)
        {
            return string.Empty;
        }

        OfflineRecognizer recognizer;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_recognizer is null || Status != ModelStatus.Ready)
            {
                throw new InvalidOperationException("Parakeet is not loaded.");
            }

            recognizer = _recognizer;
        }

        var stopwatch = Stopwatch.StartNew();

        // sherpa-onnx streams are cheap and single-use; one per utterance keeps decoding
        // isolated between queued jobs.
        using var stream = recognizer.CreateStream();
        stream.AcceptWaveform(AudioCaptureService.TargetSampleRate, samples16kMono);
        recognizer.Decode(stream);
        var text = stream.Result.Text ?? string.Empty;

        var audioSeconds = samples16kMono.Length / (double)AudioCaptureService.TargetSampleRate;
        _log.Info($"ASR: {audioSeconds:0.0}s of audio in {stopwatch.ElapsedMilliseconds} ms on {Provider} " +
                  $"(realtime factor {stopwatch.Elapsed.TotalSeconds / Math.Max(audioSeconds, 0.001):0.00}).");

        return text.Trim();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _recognizer?.Dispose();
            _recognizer = null;
            Status = ModelStatus.NotInstalled;
        }
    }

    /// <summary>
    /// Smoke-tests a freshly built recognizer with 100 ms of silence. Cheap, and the only
    /// reliable way to tell a working provider from one that failed quietly.
    /// </summary>
    private bool CanDecode(OfflineRecognizer recognizer)
    {
        try
        {
            using var stream = recognizer.CreateStream();
            stream.AcceptWaveform(AudioCaptureService.TargetSampleRate,
                new float[AudioCaptureService.TargetSampleRate / 10]);
            recognizer.Decode(stream);
            _ = stream.Result.Text;
            return true;
        }
        catch (Exception ex)
        {
            // Deliberately broad: a misconfigured native provider can surface as almost
            // anything, including NullReferenceException from the binding itself.
            _log.Warn($"Parakeet smoke test failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>A GPU load of the full-precision model moves gigabytes; a CPU fallback none.</summary>
    private const long GpuLoadThresholdMiB = 512;

    private bool TryLoad(string provider)
    {
        var stopwatch = Stopwatch.StartNew();
        var gpu = new GpuService();
        var vramBefore = gpu.TryGetMemoryUsage(out var usedBefore, out _) ? usedBefore : -1;

        try
        {
            var config = new OfflineRecognizerConfig();
            if (!TryResolveFiles(out var files))
            {
                _log.Error($"Parakeet model files are missing from {_modelDirectory}.");
                return false;
            }

            config.ModelConfig.Transducer.Encoder = files.Encoder;
            config.ModelConfig.Transducer.Decoder = files.Decoder;
            config.ModelConfig.Transducer.Joiner = files.Joiner;
            config.ModelConfig.Tokens = files.Tokens;
            config.ModelConfig.ModelType = ModelCatalog.ParakeetModelType;
            config.ModelConfig.Provider = provider;
            config.ModelConfig.NumThreads = provider == CudaProvider ? 1 : Math.Min(4, Environment.ProcessorCount);
            config.ModelConfig.Debug = 0;
            config.FeatConfig.SampleRate = AudioCaptureService.TargetSampleRate;
            config.FeatConfig.FeatureDim = 80;
            config.DecodingMethod = "greedy_search";

            var recognizer = new OfflineRecognizer(config);

            // sherpa-onnx's C API reports a failed initialisation by handing back a null
            // handle rather than throwing, so the constructor "succeeds" and the first real
            // dictation dies with a NullReferenceException instead. (Seen for real: the fp32
            // export on CUDA without cuDNN installed.) Decode a sliver of silence here so a
            // broken provider is caught while there is still a fallback to take.
            if (!CanDecode(recognizer))
            {
                recognizer.Dispose();
                _log.Error($"Parakeet loaded on {provider} but could not decode; treating it as failed.");
                return false;
            }

            _recognizer = recognizer;
            Provider = provider;
            Status = ModelStatus.Ready;

            // ONNX Runtime reports success for a CUDA session that quietly ran on the CPU, so
            // check whether anything actually moved into VRAM.
            RunningOnGpu = provider == CudaProvider && vramBefore >= 0
                           && new GpuService().TryGetMemoryUsage(out var usedAfter, out _)
                           && usedAfter - vramBefore > GpuLoadThresholdMiB;
            _log.Info($"Parakeet loaded on {provider} in {stopwatch.ElapsedMilliseconds} ms " +
                      $"({Path.GetFileName(files.Encoder)}" +
                      $"{(provider == CudaProvider ? RunningOnGpu ? ", in VRAM" : ", but NOT in VRAM" : string.Empty)}).");

            if (provider == CudaProvider && !RunningOnGpu)
            {
                // Asked for CUDA and got the CPU: better to fall back to the int8 model, which
                // is faster on the CPU than the full-precision one.
                recognizer.Dispose();
                _recognizer = null;
                Status = ModelStatus.Loading;
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException
                                       or BadImageFormatException
                                       or EntryPointNotFoundException
                                       or InvalidOperationException
                                       or ApplicationException)
        {
            _log.Error($"Parakeet failed to load on {provider}.", ex);
            _recognizer = null;
            return false;
        }
    }
}
