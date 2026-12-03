using System.Diagnostics;
using System.Threading.Channels;
using VoxKey.Core.Asr;
using VoxKey.Core.Audio;
using VoxKey.Core.Cleanup;
using VoxKey.Core.Logging;
using VoxKey.Core.Models;
using VoxKey.Core.Settings;

namespace VoxKey.Core.Pipeline;

/// <summary>Something the overlay should say about a finished job.</summary>
public enum PipelineNotice
{
    NothingHeard,
    NoTextField,
    AdminWindow,
    PasteFailed,
    TranscriptionFailed,
}

/// <summary>
/// One worker draining an unbounded channel, strictly in order (spec §6.2). Nothing the user
/// says is dropped: a new recording can start while earlier ones are still being processed,
/// and each pastes as soon as it is ready.
/// </summary>
public sealed class DictationPipeline : IAsyncDisposable
{
    private readonly Channel<DictationJob> _jobs = Channel.CreateUnbounded<DictationJob>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly IAsrEngine _asr;
    private readonly RulesCleanup _rules;
    private readonly LlmCleanupService? _llm;
    private readonly IPaster _paster;
    private readonly Func<AppSettings> _settings;
    private readonly IAppLog _log;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _worker;

    private int _queueDepth;
    private bool _disposed;

    public DictationPipeline(
        IAsrEngine asr,
        IPaster paster,
        Func<AppSettings> settings,
        LlmCleanupService? llm = null,
        IAppLog? log = null)
    {
        _asr = asr;
        _paster = paster;
        _settings = settings;
        _llm = llm;
        _log = log ?? NullLog.Instance;
        _rules = new RulesCleanup();
        _worker = Task.Run(() => RunAsync(_shutdown.Token));
    }

    /// <summary>Jobs queued plus the one in flight. Raised on the worker thread.</summary>
    public event Action<int>? QueueDepthChanged;

    /// <summary>A job finished and was pasted (or left on the clipboard).</summary>
    public event Action<DictationResult>? JobCompleted;

    /// <summary>Something worth telling the user through the overlay.</summary>
    public event Action<PipelineNotice>? Notice;

    public int QueueDepth => Volatile.Read(ref _queueDepth);

    /// <summary>Adds a recording to the back of the queue. Never blocks.</summary>
    public void Enqueue(DictationJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        ObjectDisposedException.ThrowIf(_disposed, this);

        Interlocked.Increment(ref _queueDepth);
        QueueDepthChanged?.Invoke(QueueDepth);

        if (!_jobs.Writer.TryWrite(job))
        {
            Interlocked.Decrement(ref _queueDepth);
            QueueDepthChanged?.Invoke(QueueDepth);
            _log.Error("Could not queue a dictation; the pipeline is shutting down.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _jobs.Writer.TryComplete();
        await _shutdown.CancelAsync().ConfigureAwait(false);

        try
        {
            await _worker.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _shutdown.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var job in _jobs.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await ProcessAsync(job, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // One bad job must never stop the queue.
                    _log.Error("A dictation failed.", ex);
                    Notice?.Invoke(PipelineNotice.TranscriptionFailed);
                }
                finally
                {
                    Interlocked.Decrement(ref _queueDepth);
                    QueueDepthChanged?.Invoke(QueueDepth);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ProcessAsync(DictationJob job, CancellationToken cancellationToken)
    {
        var settings = _settings();

        // 0. Is there any speech here at all? Parakeet invents a backchannel word ("Okay.",
        // "Yeah.") for very short silent clips, so a stray tap of the hotkey would otherwise
        // paste a word nobody said.
        if (!SpeechDetector.ContainsSpeech(job.Samples16kMono))
        {
            _log.Info($"No speech in {job.Duration.TotalSeconds:0.0}s of audio; not transcribing.");
            Notice?.Invoke(PipelineNotice.NothingHeard);
            return;
        }

        // 1. Speech to text, in pieces when the recording is long (see AudioChunker).
        var asrWatch = Stopwatch.StartNew();
        var raw = Transcribe(job.Samples16kMono);
        asrWatch.Stop();

        if (string.IsNullOrWhiteSpace(raw))
        {
            _log.Info($"Nothing heard in {job.Duration.TotalSeconds:0.0}s of audio.");
            Notice?.Invoke(PipelineNotice.NothingHeard);
            return;
        }

        // 2. Rules.
        var rulesText = settings.RulesCleanupEnabled ? _rules.Apply(raw) : raw;

        if (string.IsNullOrWhiteSpace(rulesText))
        {
            _log.Info("Only filler was heard.");
            Notice?.Invoke(PipelineNotice.NothingHeard);
            return;
        }

        // 3. Optional LLM pass, with the safety net.
        string? llmText = null;
        var llmTime = TimeSpan.Zero;
        var rejected = false;
        string? rejectionReason = null;
        var finalText = rulesText;

        if (ShouldRunLlm(settings, rulesText))
        {
            var (candidate, verdict, elapsed) = await _llm!
                .CleanAsync(rulesText, settings, cancellationToken)
                .ConfigureAwait(false);

            llmText = candidate;
            llmTime = elapsed;

            if (verdict.Accepted)
            {
                finalText = verdict.Text;
            }
            else
            {
                rejected = true;
                rejectionReason = verdict.Reason;
            }
        }

        // 4. Paste.
        var outcome = _paster.Paste(finalText);

        switch (outcome)
        {
            case PasteOutcome.NoTextField:
                Notice?.Invoke(PipelineNotice.NoTextField);
                break;
            case PasteOutcome.AdminWindow:
                Notice?.Invoke(PipelineNotice.AdminWindow);
                break;
            case PasteOutcome.Failed:
                Notice?.Invoke(PipelineNotice.PasteFailed);
                break;
        }

        _log.Info($"Dictation done: {job.Duration.TotalSeconds:0.0}s audio, " +
                  $"ASR {asrWatch.ElapsedMilliseconds} ms, " +
                  $"AI {(llmTime == TimeSpan.Zero ? "skipped" : $"{llmTime.TotalMilliseconds:0} ms")}" +
                  $"{(rejected ? " (rejected)" : string.Empty)}, " +
                  $"paste {outcome}.");

        JobCompleted?.Invoke(new DictationResult
        {
            JobId = job.Id,
            RawText = raw,
            RulesText = rulesText,
            LlmText = llmText,
            FinalText = finalText,
            AsrTime = asrWatch.Elapsed,
            LlmTime = llmTime,
            LlmRejectedBySafetyNet = rejected,
            LlmRejectionReason = rejectionReason,
        });
    }

    /// <summary>
    /// Transcribes the recording, splitting a long one at pauses first. Short recordings go
    /// through untouched, so the common path is exactly as it was.
    /// </summary>
    private string Transcribe(float[] samples)
    {
        var chunks = AudioChunker.Split(samples);

        if (chunks.Count <= 1)
        {
            return _asr.Transcribe(samples);
        }

        _log.Info($"Transcribing {samples.Length / (double)AudioCaptureService.TargetSampleRate:0.0}s " +
                  $"in {chunks.Count} pieces.");

        var parts = new List<string>(chunks.Count);

        foreach (var chunk in chunks)
        {
            var (offset, length) = chunk.GetOffsetAndLength(samples.Length);
            if (length == 0)
            {
                continue;
            }

            var piece = new float[length];
            Array.Copy(samples, offset, piece, 0, length);

            var text = _asr.Transcribe(piece).Trim();
            if (text.Length > 0)
            {
                parts.Add(text);
            }
        }

        return string.Join(" ", parts);
    }

    /// <summary>
    /// The LLM runs only when it is enabled, already loaded and the text is long enough to be
    /// worth it. A model still loading is skipped rather than waited for: for one utterance,
    /// latency matters more than polish (spec §6.2).
    /// </summary>
    private bool ShouldRunLlm(AppSettings settings, string rulesText) =>
        settings.LlmCleanupEnabled
        && _llm is { IsReady: true }
        && LlmCleanupService.ShouldRun(rulesText);
}
