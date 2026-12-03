using System.Diagnostics;
using System.Text;
using LLama;
using LLama.Common;
using LLama.Exceptions;
using LLama.Sampling;
using VoxKey.Core.Downloads;
using VoxKey.Core.Gpu;
using VoxKey.Core.Logging;
using VoxKey.Core.Models;
using VoxKey.Core.Settings;

namespace VoxKey.Core.Cleanup;

/// <summary>
/// The optional "Light" rewrite pass, run in-process by llama.cpp through LLamaSharp
/// (spec §6.4). Loaded on startup when enabled and disposed on toggle-off, so turning AI
/// cleanup off actually gives the VRAM back.
/// </summary>
public sealed class LlmCleanupService : IDisposable
{
    /// <summary>Enough for a long dictation plus the few-shot prompt.</summary>
    public const uint ContextSize = 2048;

    /// <summary>Below this, the LLM is skipped: it has nothing useful to do and costs latency.</summary>
    public const int MinimumWordsForLlm = 4;

    /// <summary>A GPU load of a 4B Q4 model moves ~2.6 GB; anything this small is a CPU fallback.</summary>
    private const long GpuLoadThresholdMiB = 512;

    /// <summary>
    /// What Qwen's chat template emits for its assistant turn when enable_thinking is false.
    /// LLamaSharp's LLamaTemplate does not expose that flag, so VoxKey appends the finished
    /// (empty) thinking block itself: the model picks up after it and goes straight to the
    /// answer. Without this it sometimes reasons out loud, which blows the token budget and
    /// gets the whole reply thrown out by the safety net (spec §6.4).
    /// </summary>
    private const string NoThinkingPrefill = "<think>" + Nl + Nl + "</think>" + Nl + Nl;

    private const string Nl = "\n";

    private readonly string _modelPath;
    private readonly IAppLog _log;
    private readonly Lock _gate = new();

    private LLamaWeights? _weights;
    private StatelessExecutor? _executor;
    private ModelParams? _parameters;
    private bool _disposed;

    /// <summary>Folder holding the CUDA build for this card, when one has been installed.</summary>
    public string? CudaDirectory { get; set; }

    public LlmCleanupService(string? modelPath = null, IAppLog? log = null)
    {
        _modelPath = modelPath ?? Path.Combine(
            AppPaths.ModelsDirectory, ModelCatalog.Llm.FolderName, ModelCatalog.LlmFileName);
        _log = log ?? NullLog.Instance;
    }

    public ModelStatus Status { get; private set; } = ModelStatus.NotInstalled;

    public bool IsReady => Status == ModelStatus.Ready;

    /// <summary>
    /// Whether the weights actually landed in VRAM. llama.cpp falls back to the CPU backend
    /// silently when ggml-cuda.dll cannot load its CUDA runtime dependencies, and a cleanup
    /// pass on the CPU takes seconds rather than tenths of a second — so this is measured,
    /// not assumed. See docs/MODELS.md.
    /// </summary>
    public bool RunningOnGpu { get; private set; }

    public string ModelPath => _modelPath;

    public bool FilePresent => File.Exists(_modelPath);

    /// <summary>Loads the GGUF with every layer on the GPU. Slow; call on a background thread.</summary>
    public void Load()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_weights is not null)
            {
                return;
            }

            if (!FilePresent)
            {
                Status = ModelStatus.NotInstalled;
                _log.Error($"The AI cleanup model is missing from {_modelPath}.");
                return;
            }

            Status = ModelStatus.Loading;

            // Must happen before the first native call, or LLamaSharp has already chosen.
            LlamaRuntime.Configure(_log, cudaDirectory: CudaDirectory);

            var stopwatch = Stopwatch.StartNew();

            var gpu = new GpuService();
            var vramBefore = gpu.TryGetMemoryUsage(out var usedBefore, out _) ? usedBefore : -1;

            try
            {
                _parameters = new ModelParams(_modelPath)
                {
                    ContextSize = ContextSize,
                    GpuLayerCount = int.MaxValue, // everything on the GPU
                    MainGpu = 0,
                };

                _weights = LLamaWeights.LoadFromFile(_parameters);
                _executor = new StatelessExecutor(_weights, _parameters)
                {
                    // We build the full chat prompt ourselves, few-shot turns and all.
                    ApplyTemplate = false,
                };

                Status = ModelStatus.Ready;

                // A GPU load moves gigabytes into VRAM; a CPU fallback moves none.
                var vramDelta = vramBefore >= 0 && gpu.TryGetMemoryUsage(out var usedAfter, out _)
                    ? usedAfter - vramBefore
                    : 0;
                RunningOnGpu = vramDelta > GpuLoadThresholdMiB;

                _log.Info($"AI cleanup model loaded in {stopwatch.ElapsedMilliseconds} ms " +
                          $"({_weights.ParameterCount / 1_000_000_000.0:0.0}B parameters, " +
                          $"{_weights.SizeInBytes / (1024.0 * 1024 * 1024):0.0} GB) " +
                          $"on the {(RunningOnGpu ? "GPU" : "CPU")} (VRAM +{vramDelta} MiB).");

                if (!RunningOnGpu)
                {
                    _log.Warn("AI cleanup is running on the CPU, which takes seconds per dictation. " +
                              "llama.cpp needs the CUDA 12 runtime DLLs next to ggml-cuda.dll; see docs/MODELS.md.");
                }
            }
            catch (Exception ex) when (ex is IOException
                                           or InvalidOperationException
                                           or DllNotFoundException
                                           or BadImageFormatException
                                           or OutOfMemoryException
                                           or RuntimeError)
            {
                _log.Error("The AI cleanup model failed to load.", ex);
                Unload();
                Status = ModelStatus.Error;
            }
        }
    }

    /// <summary>Frees the VRAM. Called when the user turns AI cleanup off.</summary>
    public void Unload()
    {
        lock (_gate)
        {
            _executor = null;
            _weights?.Dispose();
            _weights = null;
            _parameters = null;
            RunningOnGpu = false;

            if (Status is ModelStatus.Ready or ModelStatus.Loading)
            {
                Status = ModelStatus.NotInstalled;
                _log.Info("AI cleanup model unloaded.");
            }
        }
    }

    /// <summary>True when this text is worth sending to the model at all (spec §6.4).</summary>
    public static bool ShouldRun(string rulesText) =>
        LlmSafetyNet.CountWords(rulesText) >= MinimumWordsForLlm;

    /// <summary>
    /// Runs the cleanup and applies the safety net. Returns the candidate text and the
    /// verdict; the caller decides what to paste.
    /// </summary>
    public async Task<(string? Candidate, SafetyNetVerdict Verdict, TimeSpan Elapsed)> CleanAsync(
        string rulesText,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rulesText);
        ArgumentNullException.ThrowIfNull(settings);

        StatelessExecutor executor;
        LLamaWeights weights;

        lock (_gate)
        {
            if (_executor is null || _weights is null || Status != ModelStatus.Ready)
            {
                return (null, SafetyNetVerdict.Reject("model not loaded"), TimeSpan.Zero);
            }

            executor = _executor;
            weights = _weights;
        }

        var stopwatch = Stopwatch.StartNew();
        var prompt = BuildPrompt(weights, settings, rulesText);

        var inference = new InferenceParams
        {
            MaxTokens = MaxTokensFor(weights, rulesText),

            // Temperature 0: this is a transformation, not a creative task.
            SamplingPipeline = new GreedySamplingPipeline(),
            AntiPrompts = ["<|im_end|>", "<|endoftext|>", "</transcript>"],
        };

        var output = new StringBuilder();

        try
        {
            await foreach (var token in executor.InferAsync(prompt, inference, cancellationToken)
                               .ConfigureAwait(false))
            {
                output.Append(token);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or RuntimeError or OutOfMemoryException)
        {
            _log.Error("AI cleanup failed while generating.", ex);
            return (null, SafetyNetVerdict.Reject("generation failed"), stopwatch.Elapsed);
        }

        var candidate = output.ToString();
        var verdict = LlmSafetyNet.Evaluate(candidate, rulesText);

        if (!verdict.Accepted)
        {
            _log.Warn($"AI cleanup rejected by the safety net: {verdict.Reason}.");
        }

        return (candidate, verdict, stopwatch.Elapsed);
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
            Unload();
        }
    }

    /// <summary>
    /// System prompt, few-shot turns and the transcript, rendered with the model's own chat
    /// template. Qwen's thinking mode is switched off in the template; anything that slips
    /// through is stripped by the safety net's unwrapping.
    /// </summary>
    internal static string BuildPrompt(LLamaWeights weights, AppSettings settings, string rulesText)
    {
        var template = new LLamaTemplate(weights) { AddAssistant = true };

        template.Add("system", CleanupPromptBuilder.BuildSystemPrompt(settings.CleanupLevel, settings.CustomVocabulary));

        foreach (var turn in CleanupPromptBuilder.FewShotTurns)
        {
            template.Add(turn.Role, turn.Content);
        }

        template.Add("user", CleanupPromptBuilder.Wrap(rulesText));

        // AddAssistant leaves the prompt at the start of the assistant turn, so the prefill
        // lands exactly where the template's own no-thinking branch would have put it.
        return Encoding.UTF8.GetString(template.Apply()) + NoThinkingPrefill;
    }

    /// <summary>ceil(inputTokens × 1.5) + 32, per spec §6.4.</summary>
    internal static int MaxTokensFor(LLamaWeights weights, string rulesText)
    {
        var inputTokens = weights.Tokenize(rulesText, add_bos: false, special: false, Encoding.UTF8).Length;
        return (int)Math.Ceiling(inputTokens * 1.5) + 32;
    }
}
