using VoxKey.Core;
using VoxKey.Core.Asr;
using VoxKey.Core.Audio;
using VoxKey.Core.Cleanup;
using VoxKey.Core.Downloads;
using VoxKey.Core.Gpu;
using VoxKey.Core.Logging;
using VoxKey.Core.Models;
using VoxKey.Core.Settings;

// Developer smoke tests for the parts that need real hardware and can't be unit-tested
// (spec §10 step 3). Not shipped with the app.
//
//   dotnet run --project tools/VoxKey.Spike -- devices
//   dotnet run --project tools/VoxKey.Spike -- record [seconds]
//   dotnet run --project tools/VoxKey.Spike -- gpu
//   dotnet run --project tools/VoxKey.Spike -- catalog <url> [url...]
//   dotnet run --project tools/VoxKey.Spike -- models [parakeet|llm|all]
//   dotnet run --project tools/VoxKey.Spike -- cudaruntime
//   dotnet run --project tools/VoxKey.Spike -- gpuspeech [--install]
//   dotnet run --project tools/VoxKey.Spike -- pipeline [seconds] [asrModelDir] [llmModelPath]
//   dotnet run --project tools/VoxKey.Spike -- transcribe <file.wav> [asrModelDir] [llmModelPath]
//   dotnet run --project tools/VoxKey.Spike -- cleanupset <cases.txt> [llmModelPath]
//   dotnet run --project tools/VoxKey.Spike -- asrbench [modelDir] [passes] [seconds...]

var command = args.FirstOrDefault() ?? "help";

switch (command)
{
    case "gpu":
        Gpu();
        return 0;

    case "devices":
        Devices();
        return 0;

    case "asrbench":
        return AsrBench(
            args.Length > 1 && args[1] != "-" ? args[1] : null,
            args.Length > 2 && int.TryParse(args[2], out var p) ? p : 6,
            args.Length > 3 ? [.. args[3..].Select(double.Parse)] : [3.0]);

    case "cleanupset":
        return await CleanupSetAsync(args.Length > 1 ? args[1] : null, args.Length > 2 ? args[2] : null);

    case "transcribe":
        return await TranscribeAsync(
            args.Length > 1 ? args[1] : null,
            args.Length > 2 ? args[2] : null,
            args.Length > 3 ? args[3] : null);

    case "pipeline":
        return await PipelineAsync(
            args.Length > 1 && double.TryParse(args[1], out var secs) ? secs : 0,
            args.Length > 2 ? args[2] : null,
            args.Length > 3 ? args[3] : null);

    case "cudaruntime":
        return await CudaRuntimeAsync();

    case "gpuspeech":
        return await GpuSpeechAsync(args.Contains("--install"));

    case "models":
        return await ModelsAsync(args.Length > 1 ? args[1] : "all");

    case "catalog":
        return await CatalogAsync(args.Skip(1).ToArray());

    case "record":
        await RecordAsync(args.Length > 1 && double.TryParse(args[1], out var s) ? s : 3.0);
        return 0;

    default:
        Console.WriteLine("Usage: VoxKey.Spike <gpu|devices|record [seconds]|catalog <url>...|models [which]|cudaruntime|gpuspeech [--install]|pipeline [seconds]|transcribe <file.wav>|cleanupset <cases.txt>|asrbench>");
        return 1;
}

static void Gpu()
{
    var result = new GpuService().Detect();
    Console.WriteLine(result.IsUsable
        ? $"{result.Info}  (AI cleanup: {(result.SupportsLlmCleanup ? "yes" : "no")})"
        : $"No usable GPU: {result.Failure} — {result.Detail}");
}

static void Devices()
{
    using var audio = new AudioCaptureService();
    foreach (var device in audio.GetCaptureDevices())
    {
        Console.WriteLine($"{(device.IsSystemDefault ? "*" : " ")} {device.Name}");
        if (device.Id is not null)
        {
            Console.WriteLine($"    {device.Id}");
        }
    }
}

static async Task RecordAsync(double seconds)
{
    using var audio = new AudioCaptureService();

    var peak = 0.0;
    audio.LevelChanged += level => peak = Math.Max(peak, level);
    audio.DeviceLost += reason => Console.Error.WriteLine($"Device lost: {reason}");

    Console.WriteLine($"Recording {seconds:0.#}s from the system default mic — say something…");
    audio.StartRecording(null);

    var meterEnd = DateTime.UtcNow.AddSeconds(seconds);
    while (DateTime.UtcNow < meterEnd)
    {
        await Task.Delay(100);
        Console.Write($"\r  level {new string('#', (int)(peak * 40)),-40} ");
        peak = 0;
    }

    var samples = audio.StopRecordingAndTake();
    Console.WriteLine();

    if (samples.Length == 0)
    {
        Console.Error.WriteLine("No audio captured.");
        return;
    }

    var rms = Math.Sqrt(samples.Sum(x => (double)x * x) / samples.Length);
    var max = samples.Max(Math.Abs);
    Console.WriteLine($"Captured {samples.Length} samples = {samples.Length / (double)AudioCaptureService.TargetSampleRate:0.00}s " +
                      $"at {AudioCaptureService.TargetSampleRate} Hz mono");
    Console.WriteLine($"RMS {rms:0.0000} ({20 * Math.Log10(Math.Max(rms, 1e-9)):0.0} dBFS), peak {max:0.0000}");
}


/// <summary>
/// Runs a file of raw transcripts through rules + LLM cleanup and prints the result for each,
/// so two models (or two quantisations) can be diffed against the same inputs. No audio and
/// no ASR involved: this isolates the cleanup pass.
/// </summary>
static async Task<int> CleanupSetAsync(string? casesPath, string? llmModelPath)
{
    if (casesPath is null || !File.Exists(casesPath))
    {
        Console.Error.WriteLine("Usage: VoxKey.Spike cleanupset <cases.txt> [llmModelPath]");
        return 1;
    }

    var log = new ConsoleLog();
    var cases = File.ReadAllLines(casesPath)
        .Select(line => line.Trim())
        .Where(line => line.Length > 0 && !line.StartsWith('#'))
        .ToArray();

    LlamaRuntime.Configure(log);
    using var llm = new LlmCleanupService(llmModelPath, log: log);
    llm.Load();

    if (!llm.IsReady)
    {
        Console.Error.WriteLine("  LLM failed to load");
        return 1;
    }

    Console.WriteLine($"MODEL {Path.GetFileName(llm.ModelPath)} on {(llm.RunningOnGpu ? "GPU" : "CPU")}");
    Console.WriteLine($"CASES {cases.Length}");
    Console.WriteLine();

    var settings = new AppSettings { CustomVocabulary = ["SnakeDoc", "Firestore", "VoxKey"] };
    var rules = new RulesCleanup();
    var rejected = 0;
    var totalMs = 0.0;

    for (var i = 0; i < cases.Length; i++)
    {
        var rulesText = rules.Apply(cases[i]);
        var (_, verdict, elapsed) = await llm.CleanAsync(rulesText, settings);
        totalMs += elapsed.TotalMilliseconds;

        if (!verdict.Accepted)
        {
            rejected++;
        }

        // One line per case, so two runs diff cleanly.
        var final = (verdict.Accepted ? verdict.Text : rulesText).Replace((char)10, ' ');
        Console.WriteLine($"[{i + 1:00}] {final}");
        if (!verdict.Accepted)
        {
            Console.WriteLine($"     ^ REJECTED: {verdict.Reason}");
        }
    }

    Console.WriteLine();
    Console.WriteLine($"SUMMARY rejected {rejected}/{cases.Length}, mean {totalMs / cases.Length:N0} ms");
    return 0;
}

/// <summary>
/// Benchmarks Parakeet on its own, with nothing else holding VRAM, so the int8 and fp32
/// exports can be compared on equal terms. Reports the provider actually used, VRAM taken by
/// the model, and per-pass timings.
/// </summary>
static int AsrBench(string? modelDirectory, int passes, double[] durations)
{
    var log = new ConsoleLog();
    var gpu = new GpuService(log);

    long Used() => gpu.TryGetMemoryUsage(out var used, out _) ? used : -1;

    NativeLibraryLoader.TryPreferCudaNatives(log);

    var before = Used();
    using var asr = new ParakeetService(modelDirectory, log: log);
    Console.WriteLine($"Model folder: {asr.ModelDirectory}");

    if (!asr.FilesPresent)
    {
        Console.Error.WriteLine("  model files not found in that folder");
        return 1;
    }

    var started = DateTime.UtcNow;
    asr.Load();
    if (asr.Status != ModelStatus.Ready)
    {
        return 1;
    }

    Console.WriteLine($"Provider: {asr.Provider}   load {(DateTime.UtcNow - started).TotalSeconds:0.0}s   " +
                      $"VRAM +{Used() - before} MiB");

    // Quiet noise is enough to time the encoder; transcript quality is what `transcribe` is
    // for. Several durations show how the cost scales, which is the interesting part: a long
    // dictation is not simply a short one repeated.
    var random = new Random(1);

    Console.WriteLine();
    Console.WriteLine($"{"audio",8}  {"median ms",10}  {"RTF",7}  {"ms/s of audio",14}");

    foreach (var seconds in durations)
    {
        var samples = new float[(int)(AudioCaptureService.TargetSampleRate * seconds)];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)((random.NextDouble() - 0.5) * 0.02);
        }

        var timings = new List<double>();
        for (var pass = 1; pass <= passes; pass++)
        {
            started = DateTime.UtcNow;
            asr.Transcribe(samples);
            timings.Add((DateTime.UtcNow - started).TotalMilliseconds);
        }

        // Drop the first pass: it carries warm-up.
        var warm = timings.Count > 1 ? timings.Skip(1).Order().ToList() : timings;
        var median = warm[warm.Count / 2];

        Console.WriteLine($"{seconds,7:N0}s  {median,10:N0}  {median / (seconds * 1000),7:0.000}  " +
                          $"{median / seconds,14:N0}");
    }

    Console.WriteLine();
    Console.WriteLine($"  VRAM now {Used()} MiB");
    return 0;
}

/// <summary>
/// Runs a WAV file through the whole pipeline: Parakeet, rule-based cleanup, then the LLM
/// pass with its safety net. Lets real speech be tested without a human at the microphone.
/// </summary>
static async Task<int> TranscribeAsync(string? path, string? asrModelDirectory = null, string? llmModelPath = null)
{
    if (path is null || !File.Exists(path))
    {
        Console.Error.WriteLine("Usage: VoxKey.Spike transcribe <file.wav>");
        return 1;
    }

    var log = new ConsoleLog();
    var samples = LoadAs16kMono(path);
    Console.WriteLine($"{Path.GetFileName(path)}: {samples.Length / (double)AudioCaptureService.TargetSampleRate:0.00}s");

    NativeLibraryLoader.TryPreferCudaNatives(log);

    using var asr = new ParakeetService(asrModelDirectory, log: log);
    asr.Load();
    if (asr.Status != ModelStatus.Ready)
    {
        return 1;
    }

    var started = DateTime.UtcNow;
    var raw = asr.Transcribe(samples);
    var asrMs = (DateTime.UtcNow - started).TotalMilliseconds;

    Console.WriteLine();
    Console.WriteLine($"  raw   : {raw}");

    if (string.IsNullOrWhiteSpace(raw))
    {
        Console.WriteLine("  (nothing heard)");
        return 0;
    }

    var rules = new RulesCleanup().Apply(raw);
    Console.WriteLine($"  rules : {rules}");

    LlamaRuntime.Configure(log);
    using var llm = new LlmCleanupService(llmModelPath, log: log);
    llm.Load();

    if (!llm.IsReady)
    {
        Console.WriteLine($"  final : {rules}   (AI cleanup unavailable)");
        return 0;
    }

    var settings = new AppSettings { CustomVocabulary = ["SnakeDoc", "VoxKey"] };
    var (candidate, verdict, elapsed) = await llm.CleanAsync(rules, settings);

    Console.WriteLine($"  llm   : {candidate}");
    Console.WriteLine($"  final : {(verdict.Accepted ? verdict.Text : rules + "   [rejected: " + verdict.Reason + "]")}");
    Console.WriteLine();
    Console.WriteLine($"  ASR {asrMs:N0} ms on {asr.Provider} | AI {elapsed.TotalMilliseconds:N0} ms " +
                      $"on {(llm.RunningOnGpu ? "GPU" : "CPU")}");
    return 0;
}

/// <summary>Reads any WAV and converts it to the 16 kHz mono float32 Parakeet expects.</summary>
static float[] LoadAs16kMono(string path)
{
    using var reader = new NAudio.Wave.AudioFileReader(path);

    NAudio.Wave.ISampleProvider source = reader;
    if (source.WaveFormat.Channels > 1)
    {
        source = new MonoFromAny(source);
    }

    if (source.WaveFormat.SampleRate != AudioCaptureService.TargetSampleRate)
    {
        source = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(
            source, AudioCaptureService.TargetSampleRate);
    }

    var all = new List<float>();
    var buffer = new float[4096];
    while (true)
    {
        var read = source.Read(buffer);
        if (read == 0)
        {
            break;
        }

        all.AddRange(buffer.AsSpan(0, read));
    }

    return all.ToArray();
}

/// <summary>
/// The spec's step 3 spike, runnable headlessly: loads Parakeet and the cleanup LLM into one
/// process, reports VRAM for each, transcribes a clip and runs the Light cleanup prompt,
/// printing timings. With a seconds argument it records from the microphone first; without
/// one it transcribes a synthetic clip, which still exercises the whole ASR path.
/// </summary>
static async Task<int> PipelineAsync(double recordSeconds, string? asrModelDirectory = null, string? llmModelPath = null)
{
    var log = new ConsoleLog();
    var gpu = new GpuService(log);

    void Vram(string label)
    {
        if (gpu.TryGetMemoryUsage(out var used, out var total))
        {
            Console.WriteLine($"  VRAM {label,-22} {used,5:N0} / {total:N0} MiB");
        }
    }

    var detection = gpu.Detect();
    Console.WriteLine(detection.IsUsable ? $"GPU: {detection.Info}" : $"GPU: unusable ({detection.Detail})");
    Vram("at start");

    NativeLibraryLoader.TryPreferCudaNatives(log);

    float[] samples;
    if (recordSeconds > 0)
    {
        using var audio = new AudioCaptureService(log);
        Console.WriteLine($"Recording {recordSeconds:0.#}s - speak now...");
        audio.StartRecording(null);
        await Task.Delay(TimeSpan.FromSeconds(recordSeconds));
        samples = audio.StopRecordingAndTake();
    }
    else
    {
        // Three seconds of quiet noise: not speech, but it drives the real encoder, decoder
        // and joiner, which is what the DLL-compatibility half of the spike is about.
        var random = new Random(1);
        samples = new float[AudioCaptureService.TargetSampleRate * 3];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)((random.NextDouble() - 0.5) * 0.02);
        }
    }

    Console.WriteLine($"Audio: {samples.Length / (double)AudioCaptureService.TargetSampleRate:0.00}s");

    using var asr = new ParakeetService(asrModelDirectory, log: log);
    var started = DateTime.UtcNow;
    asr.Load();
    Console.WriteLine($"Parakeet: {asr.Status} on {asr.Provider} in {(DateTime.UtcNow - started).TotalSeconds:0.0}s");

    if (asr.Status != ModelStatus.Ready)
    {
        return 1;
    }

    Vram("after Parakeet");

    // CUDA pays kernel warm-up on the first inference, so a single measurement flatters the
    // CPU build. Transcribe several times and report each.
    var transcript = string.Empty;
    for (var pass = 1; pass <= 4; pass++)
    {
        started = DateTime.UtcNow;
        transcript = asr.Transcribe(samples);
        var ms = (DateTime.UtcNow - started).TotalMilliseconds;
        Console.WriteLine($"ASR pass {pass}: {ms,6:N0} ms  (realtime factor " +
                          $"{ms / 1000.0 / (samples.Length / (double)AudioCaptureService.TargetSampleRate):0.00})" +
                          (pass == 1 ? "   <- includes warm-up" : string.Empty));
    }

    Console.WriteLine($"Transcript: \"{transcript}\"");

    LlamaRuntime.Configure(log, verbose: true);

    using var llm = new LlmCleanupService(llmModelPath, log: log);
    if (!llm.FilePresent)
    {
        Console.WriteLine("AI cleanup model is not installed; stopping here.");
        return 0;
    }

    started = DateTime.UtcNow;
    llm.Load();
    Console.WriteLine($"LLM: {llm.Status} in {(DateTime.UtcNow - started).TotalSeconds:0.0}s " +
                      $"({Path.GetFileName(llm.ModelPath)}, {(llm.RunningOnGpu ? "GPU" : "CPU")})");

    if (!llm.IsReady)
    {
        return 1;
    }

    Vram("both models loaded");

    var settings = new AppSettings { CustomVocabulary = ["SnakeDoc", "Firestore"] };
    var cases = new[]
    {
        "Um, so I was thinking we could, uh, ship the installer on Tuesday, no, Wednesday.",
        "Can you tell me what the capital of France is?",
        "I need to, I need to finish the snakedoc report before the meeting at 3, I mean 4.",
    };

    foreach (var input in cases)
    {
        var rules = new RulesCleanup().Apply(input);
        var (candidate, verdict, elapsed) = await llm.CleanAsync(rules, settings);

        Console.WriteLine();
        Console.WriteLine($"  in    : {input}");
        Console.WriteLine($"  rules : {rules}");
        Console.WriteLine($"  llm   : {candidate?.Replace((char)10, ' ')}");
        Console.WriteLine($"  final : {(verdict.Accepted ? verdict.Text : rules + "   [rejected: " + verdict.Reason + "]")}");
        Console.WriteLine($"  took  : {elapsed.TotalMilliseconds:N0} ms");

        if (candidate?.Contains("<think>", StringComparison.OrdinalIgnoreCase) == true)
        {
            Console.WriteLine("  WARNING: the model emitted a <think> block; no-thinking is not taking effect.");
        }
    }

    Console.WriteLine();
    Vram("after cleanup");
    return 0;
}

/// <summary>
/// Installs the CUDA build this machine's GPU needs, exactly as first run does, on the
/// console so the download and extraction can be watched.
/// </summary>
static async Task<int> CudaRuntimeAsync()
{
    var log = new ConsoleLog();
    var gpu = new GpuService(log).Detect();

    Console.WriteLine(gpu.Info is null ? "No GPU detected." : $"GPU: {gpu.Info}");

    var flavour = CudaCatalog.SelectFor(gpu.Info);
    if (flavour is null)
    {
        Console.Error.WriteLine(CudaCatalog.ExplainUnsupported(gpu.Info));
        return 1;
    }

    var runtime = new CudaRuntimeService(log: log);
    var directory = runtime.DirectoryFor(flavour);

    Console.WriteLine($"Needs: {flavour.Id}  ({flavour.TotalBytes / (1024.0 * 1024):N0} MB over " +
                      $"{flavour.AllPackages.Count} package(s))");
    Console.WriteLine($"Target: {directory}");

    if (runtime.IsInstalled(flavour))
    {
        Console.WriteLine($"{flavour.Id} is already installed.");
        return 0;
    }

    var lastPercent = -1;
    var progress = new Progress<DownloadProgress>(update =>
    {
        var percent = (int)(update.Fraction * 100);
        if (percent == lastPercent)
        {
            return;
        }

        lastPercent = percent;
        Console.WriteLine($"  {percent,3}%  {update.FileName}");
    });

    try
    {
        var started = DateTime.UtcNow;
        await runtime.InstallAsync(flavour, progress);
        Console.WriteLine($"Installed in {(DateTime.UtcNow - started).TotalSeconds:N0}s");
    }
    catch (ModelDownloadException ex)
    {
        Console.Error.WriteLine($"FAILED: {ex.Message}");
        return 1;
    }

    foreach (var name in flavour.AllLibraries.Append(CudaRuntimeService.SharedCpuLibrary))
    {
        var path = Path.Combine(directory, name);
        Console.WriteLine($"  {new FileInfo(path).Length / (1024.0 * 1024),8:N1} MB  {name}");
    }

    return 0;
}

/// <summary>
/// Dry-runs the GPU speech-to-text path (spec §12, decision 34). Reports what the shipped
/// VRAM gate makes of this card, exactly what turning the Settings override on would
/// download, and what the VRAM arithmetic predicts. With --install it fetches the pieces and
/// then actually loads the full-precision model, so "would this work here" can be answered
/// on a card nobody on the project owns without first committing to the switch.
/// </summary>
static async Task<int> GpuSpeechAsync(bool install)
{
    // Measured on an RTX 3060 Laptop (docs/MODELS.md); used only for the projection below.
    const long Fp32SpeechVramMiB = 3_375;
    const long CleanupVramMiB = 2_701;

    var log = new ConsoleLog();
    var gpuService = new GpuService(log);
    var gpu = gpuService.Detect();

    Console.WriteLine(gpu.Info is null ? "No GPU detected." : $"GPU:     {gpu.Info}");
    if (gpu.Info is null)
    {
        return 1;
    }

    // ---- What the shipped logic makes of this card ----

    var flavour = CudaCatalog.SelectFor(gpu.Info);
    var canRun = CudaCatalog.CanRunGpuSpeech(gpu.Info);
    var automatic = CudaCatalog.SupportsGpuSpeech(gpu.Info);
    var settings = new SettingsService(log: log).Load();

    Console.WriteLine($"Backend: {flavour?.Id ?? "none"}");
    Console.WriteLine();
    void Line(string label, string value) => Console.WriteLine($"  {label,-44}: {value}");

    Line("CUDA speech runtime for this architecture", canRun ? "yes" : "NO");
    Line($"VRAM {gpu.Info.TotalMemoryMiB:N0} MiB vs the {CudaCatalog.GpuSpeechVramThresholdMiB:N0} MiB gate",
        automatic ? "over - on automatically" : "under");
    Line("'Run speech-to-text on the GPU' setting", settings.ForceGpuSpeech ? "on" : "off");
    Line("=> VoxKey would run speech on",
        CudaCatalog.ShouldUseGpuSpeech(gpu.Info, settings.ForceGpuSpeech) ? "the GPU" : "the CPU");

    if (!canRun)
    {
        Console.WriteLine();
        Console.Error.WriteLine("This card cannot run speech on the GPU whatever the setting says: " +
                                CudaCatalog.ExplainUnsupported(gpu.Info));
        return 1;
    }

    // ---- What turning it on would cost ----

    var downloads = new ModelDownloadService(log: log);
    var runtime = new CudaRuntimeService(log: log);
    var model = ModelCatalog.ParakeetGpu;

    var modelInstalled = downloads.IsInstalled(model);
    var runtimeInstalled = runtime.IsSpeechInstalled(flavour!);

    var toFetch = (modelInstalled ? 0 : model.TotalBytes) + (runtimeInstalled ? 0 : flavour!.SpeechBytes);

    static string Mb(long bytes) => $"{bytes / (1024.0 * 1024):N0} MB";

    Console.WriteLine();
    Console.WriteLine("Would download:");
    Console.WriteLine($"  {Mb(model.TotalBytes),10}  {model.Id,-28} " +
                      $"{(modelInstalled ? "already installed" : "MISSING")}");
    Console.WriteLine($"  {Mb(flavour!.SpeechBytes),10}  {flavour.Id + "-speech",-28} " +
                      $"{(runtimeInstalled ? "already installed" : "MISSING")}");
    Console.WriteLine($"  {Mb(toFetch),10}  total still to fetch");
    Console.WriteLine();
    Console.WriteLine($"  model   -> {Path.Combine(downloads.ModelsDirectory, model.FolderName)}");
    Console.WriteLine($"  runtime -> {runtime.SpeechDirectoryFor(flavour)}");

    // ---- What the VRAM arithmetic says ----

    var wantsLlm = gpu.SupportsLlmCleanup && settings.LlmCleanupEnabled;
    var predicted = Fp32SpeechVramMiB + (wantsLlm ? CleanupVramMiB : 0);
    var headroom = gpu.Info.TotalMemoryMiB - predicted;

    Console.WriteLine();
    Console.WriteLine("Projected VRAM (from this project's measurements, not from your card):");
    Console.WriteLine($"  {Fp32SpeechVramMiB,8:N0} MiB  full-precision speech model");
    if (wantsLlm)
    {
        Console.WriteLine($"  {CleanupVramMiB,8:N0} MiB  AI cleanup model");
    }
    Console.WriteLine($"  {predicted,8:N0} MiB  of {gpu.Info.TotalMemoryMiB:N0} MiB, leaving {headroom:N0} MiB");
    Console.WriteLine();
    Console.WriteLine(headroom switch
    {
        < 500 => "  VERDICT: do not. A card with 15 MiB spare was measured taking 4.9 s per\n" +
                 "           cleanup instead of 0.5 s. Leave speech on the CPU.",
        < 1_500 => "  VERDICT: risky. The one configuration measured near this much headroom\n" +
                   "           (1,115 MiB) was fine, but that is a single data point.",
        _ => "  VERDICT: should be comfortable - more headroom than any configuration\n" +
             "           measured here that worked.",
    });

    if (!install)
    {
        Console.WriteLine();
        Console.WriteLine(toFetch > 0
            ? $"Dry run. Re-run with --install to fetch {Mb(toFetch)} and load-test the model."
            : "Dry run. Everything is present; re-run with --install to load-test the model.");
        return 0;
    }

    // ---- Fetch whatever is missing ----

    if (!modelInstalled || !runtimeInstalled)
    {
        var lastLine = string.Empty;
        var progress = new Progress<DownloadProgress>(update =>
        {
            var line = $"  {update.FileName,-24} {update.Fraction,7:P1}";
            if (line == lastLine)
            {
                return;
            }

            lastLine = line;
            Console.WriteLine(line);
        });

        try
        {
            if (!modelInstalled)
            {
                Console.WriteLine();
                Console.WriteLine($"Downloading {model.DisplayName}…");
                await downloads.DownloadAsync(model, progress);
            }

            if (!runtimeInstalled)
            {
                Console.WriteLine();
                Console.WriteLine($"Downloading the {flavour.Id} speech runtime…");
                await runtime.InstallSpeechAsync(flavour, progress);
            }
        }
        catch (ModelDownloadException ex)
        {
            Console.Error.WriteLine($"FAILED: {ex.Message}");
            return 1;
        }
    }

    // ---- Does it actually land in VRAM? ----

    Console.WriteLine();
    Console.WriteLine("Loading the full-precision model on the GPU…");

    long Used() => gpuService.TryGetMemoryUsage(out var used, out _) ? used : -1;

    var before = Used();
    var started = DateTime.UtcNow;

    using var asr = new ParakeetService(
        Path.Combine(downloads.ModelsDirectory, model.FolderName),
        log: log)
    {
        CudaNativeDirectory = runtime.SpeechDirectoryFor(flavour),
    };

    asr.Load();
    var elapsed = DateTime.UtcNow - started;

    if (asr.Status != ModelStatus.Ready)
    {
        Console.Error.WriteLine($"FAILED to load (status {asr.Status}) - see the log above.");
        return 1;
    }

    Console.WriteLine($"  provider {asr.Provider}, loaded in {elapsed.TotalSeconds:0.0}s, " +
                      $"VRAM +{Used() - before:N0} MiB");

    if (!asr.RunningOnGpu)
    {
        // The CPU build of sherpa-onnx accepts provider="cuda" and silently falls back, so
        // "cuda" on its own proves nothing - the VRAM delta is the real check.
        Console.Error.WriteLine();
        Console.Error.WriteLine("The model did NOT end up in VRAM. VoxKey would fall back to the " +
                                "int8 model on the CPU. Turning the setting on would gain nothing.");
        return 1;
    }

    // One real decode, so the answer covers the convolutions cuDNN is actually needed for
    // rather than just the allocation.
    var samples = new float[AudioCaptureService.TargetSampleRate * 3];
    var random = new Random(1);
    for (var i = 0; i < samples.Length; i++)
    {
        samples[i] = (float)((random.NextDouble() - 0.5) * 0.002);
    }

    var decodeStarted = DateTime.UtcNow;
    asr.Transcribe(samples);
    Console.WriteLine($"  decoded 3.0s of audio in {(DateTime.UtcNow - decodeStarted).TotalMilliseconds:N0} ms");

    Console.WriteLine();
    Console.WriteLine("GPU speech-to-text works on this card. Turn on 'Run speech-to-text on " +
                      "the GPU' in Settings and restart VoxKey to use it.");
    Console.WriteLine("If AI cleanup becomes slow afterwards, that is the headroom problem - " +
                      "turn it back off.");
    return 0;
}

/// <summary>
/// Downloads and verifies the models the app needs, exactly as first run would, but on the
/// console so progress and checksum failures are visible.
/// </summary>
static async Task<int> ModelsAsync(string which)
{
    var wanted = which.ToLowerInvariant() switch
    {
        "parakeet" => new[] { ModelCatalog.Parakeet },
        "llm" or "qwen" => [ModelCatalog.Llm],
        _ => ModelCatalog.All.ToArray(),
    };

    var downloads = new ModelDownloadService(log: new ConsoleLog());
    Console.WriteLine($"Models folder: {downloads.ModelsDirectory}");

    foreach (var model in wanted)
    {
        if (downloads.IsInstalled(model))
        {
            Console.WriteLine($"{model.DisplayName}: already installed and verified.");
            continue;
        }

        Console.WriteLine($"{model.DisplayName} ({model.TotalBytes / (1024.0 * 1024):N0} MB)");

        var lastLine = string.Empty;
        var progress = new Progress<DownloadProgress>(update =>
        {
            var line = $"  {update.FileName,-22} {update.Fraction,7:P1} " +
                       $"({update.BytesReceived / (1024.0 * 1024):N0} / {update.TotalBytes / (1024.0 * 1024):N0} MB)";
            if (line == lastLine)
            {
                return;
            }

            lastLine = line;
            Console.WriteLine(line);
        });

        try
        {
            var started = DateTime.UtcNow;
            await downloads.DownloadAsync(model, progress);
            Console.WriteLine($"  verified in {(DateTime.UtcNow - started).TotalSeconds:N0}s");
        }
        catch (ModelDownloadException ex)
        {
            Console.Error.WriteLine($"  FAILED: {ex.Message}");
            return 1;
        }
    }

    return 0;
}

/// <summary>
/// Prints the exact size and SHA-256 for each URL, in the shape ModelCatalog.cs wants
/// (spec §10 step 4).
///
/// For a Hugging Face file the authoritative hash is the one in its Git LFS pointer, which
/// the /raw/ URL serves as a few bytes of text. The ETag headers are NOT reliable for this:
/// a CDN can and does serve its own, which is how an early version of this tool pinned four
/// wrong checksums. Anything that is not an LFS pointer is streamed and hashed instead.
/// </summary>
static async Task<int> CatalogAsync(string[] urls)
{
    if (urls.Length == 0)
    {
        Console.Error.WriteLine("Usage: VoxKey.Spike catalog <url> [url...]");
        return 1;
    }

    using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
    var failures = 0;

    foreach (var url in urls)
    {
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await http.SendAsync(head, HttpCompletionOption.ResponseHeadersRead);

            if (!response.IsSuccessStatusCode)
            {
                Console.Error.WriteLine($"{url} -> HTTP {(int)response.StatusCode}");
                failures++;
                continue;
            }

            var bytes = response.Content.Headers.ContentLength ?? 0;
            var name = Path.GetFileName(new Uri(url).AbsolutePath);

            var pointer = await ReadLfsPointerAsync(http, url);
            string sha;

            if (pointer is not null)
            {
                sha = pointer.Value.Sha256;
                bytes = pointer.Value.Bytes;
            }
            else
            {
                Console.Error.WriteLine($"    ({name} is not LFS-backed; downloading to hash it)");
                await using var stream = await http.GetStreamAsync(url);
                using var hasher = System.Security.Cryptography.SHA256.Create();
                sha = Convert.ToHexStringLower(await hasher.ComputeHashAsync(stream));
            }

            Console.WriteLine($"new ModelFile(\"{name}\", \"{url}\", \"{sha}\", {bytes}),");
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"{url} -> {ex.Message}");
            failures++;
        }
    }

    return failures == 0 ? 0 : 1;
}

/// <summary>
/// Fetches the Git LFS pointer behind a Hugging Face /resolve/ URL. Returns null when the
/// file is stored inline rather than in LFS, or when the URL is not a Hugging Face one.
/// </summary>
static async Task<(string Sha256, long Bytes)?> ReadLfsPointerAsync(HttpClient http, string url)
{
    if (!url.Contains("/resolve/", StringComparison.Ordinal))
    {
        return null;
    }

    var rawUrl = url.Replace("/resolve/", "/raw/", StringComparison.Ordinal);

    string text;
    try
    {
        text = await http.GetStringAsync(rawUrl);
    }
    catch (HttpRequestException)
    {
        return null;
    }

    if (!text.StartsWith("version https://git-lfs", StringComparison.Ordinal))
    {
        return null;
    }

    string? sha = null;
    long bytes = 0;

    foreach (var line in text.Split((char)10))
    {
        if (line.StartsWith("oid sha256:", StringComparison.Ordinal))
        {
            sha = line["oid sha256:".Length..].Trim();
        }
        else if (line.StartsWith("size ", StringComparison.Ordinal)
                 && long.TryParse(line[5..].Trim(), out var parsed))
        {
            bytes = parsed;
        }
    }

    return sha is { Length: 64 } && bytes > 0 ? (sha, bytes) : null;
}

/// <summary>Averages N channels to one, for WAV files that are not already mono.</summary>
sealed class MonoFromAny(NAudio.Wave.ISampleProvider source) : NAudio.Wave.ISampleProvider
{
    private readonly int _channels = source.WaveFormat.Channels;
    private float[] _scratch = [];

    public NAudio.Wave.WaveFormat WaveFormat { get; } =
        NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);

    public int Read(Span<float> buffer)
    {
        var wanted = buffer.Length * _channels;
        if (_scratch.Length < wanted)
        {
            _scratch = new float[wanted];
        }

        var read = source.Read(_scratch.AsSpan(0, wanted));
        var frames = read / _channels;

        for (var frame = 0; frame < frames; frame++)
        {
            var sum = 0f;
            for (var channel = 0; channel < _channels; channel++)
            {
                sum += _scratch[(frame * _channels) + channel];
            }

            buffer[frame] = sum / _channels;
        }

        return frames;
    }
}

/// <summary>Writes the service's own log lines to the console.</summary>
sealed class ConsoleLog : IAppLog
{
    public void Info(string message) => Console.WriteLine($"  [info] {message}");

    public void Warn(string message) => Console.WriteLine($"  [warn] {message}");

    public void Error(string message, Exception? exception = null) =>
        Console.Error.WriteLine($"  [error] {message} {exception?.Message}");
}
