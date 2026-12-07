using System.Windows;
using System.Windows.Threading;
using VoxKey.App.Interop;
using VoxKey.App.Services;
using VoxKey.App.ViewModels;
using VoxKey.App.Views;
using VoxKey.Core;
using VoxKey.Core.Asr;
using VoxKey.Core.Audio;
using VoxKey.Core.Cleanup;
using VoxKey.Core.Downloads;
using VoxKey.Core.Gpu;
using VoxKey.Core.Hotkeys;
using VoxKey.Core.Logging;
using VoxKey.Core.Models;
using VoxKey.Core.Pipeline;
using VoxKey.Core.Settings;
using VoxKey.Core.Startup;

namespace VoxKey.App;

/// <summary>
/// Composition root and startup sequence (spec §6.9). Owns every service, wires the hotkey
/// state machine to audio, cues, the overlay and the pipeline, and keeps the tray in step.
/// Everything here runs on the UI thread unless noted.
/// </summary>
public sealed class AppHost : IAsyncDisposable
{
    /// <summary>
    /// How often the state machine is pulsed while it is timing something. 25 ms is well
    /// inside the 250 ms hold threshold and costs nothing when idle, because the timer only
    /// runs while the machine asks for it.
    /// </summary>
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(25);

    private readonly FileLog _log;
    private readonly AppState _state = new();
    private readonly DispatcherTimer _tickTimer;

    private SettingsService _settingsService = null!;
    private AppSettings _settings = null!;
    private GpuDetectionResult _gpu = null!;
    private ThemeService _theme = null!;
    private AudioCaptureService _audio = null!;
    private SoundCueService _cues = null!;
    private OverlayController _overlay = null!;
    private TrayIconController _tray = null!;
    private KeyboardHook _hook = null!;
    private HotkeyStateMachine _machine = null!;
    private StartWithWindows _startWithWindows = null!;
    private ParakeetService _asr = null!;
    private LlmCleanupService? _llm;
    private DictationPipeline _pipeline = null!;
    private SettingsViewModel? _settingsViewModel;
    private SettingsWindow? _settingsWindow;

    private DateTime _recordingStartedUtc;
    private ushort _hotkeyVirtualKey = VirtualKeys.RightControl;
    private CudaRuntimeService? _cudaRuntime;
    private CudaFlavour? _cudaFlavour;

    /// <summary>Set when this card has room to run speech-to-text on the GPU as well.</summary>
    private bool _gpuSpeech;
    private bool _disposed;

    public AppHost()
    {
        _log = new FileLog();
        _tickTimer = new DispatcherTimer { Interval = TickInterval };
        _tickTimer.Tick += (_, _) => OnTick();
    }

    public IAppLog Log => _log;

    /// <summary>
    /// Runs the startup sequence. Returns false when the app should exit immediately (no
    /// usable GPU, or the user cancelled the first-run download).
    /// </summary>
    public bool Start(SingleInstanceGuard guard)
    {
        _log.Info($"VoxKey starting (version {typeof(AppHost).Assembly.GetName().Version}).");

        guard.OpenSettingsRequested += () =>
            Application.Current.Dispatcher.BeginInvoke(ShowSettings);
        guard.StartListening();

        // 1. GPU gate, before anything expensive.
        _gpu = new GpuService(_log).Detect();
        _theme = new ThemeService(_log);

        if (!_gpu.IsUsable)
        {
            _log.Error($"No usable NVIDIA GPU: {_gpu.Failure} — {_gpu.Detail}");
            _theme.Apply(AppTheme.FollowWindows);
            new GpuDialog(_gpu, _theme).ShowDialog();
            return false;
        }

        // 2. Settings.
        _settingsService = new SettingsService(log: _log);
        _settings = _settingsService.Load();

        if (!_gpu.SupportsLlmCleanup && _settings.LlmCleanupEnabled)
        {
            _log.Info($"Only {_gpu.Info!.TotalMemoryMiB} MiB of VRAM; AI cleanup stays off.");
            _settings.LlmCleanupEnabled = false;
            _settingsService.Save(_settings);
        }

        _theme.Apply(_settings.Theme);

        // 3. Start-with-Windows: the registry wins over the settings file.
        _startWithWindows = new StartWithWindows(log: _log);
        _settings.StartWithWindows = _startWithWindows.Reconcile(_settings.StartWithWindows);
        _settingsService.Save(_settings);

        // 4. Services.
        NativeLibraryLoader.TryPreferCudaNatives(_log);

        // CUDA 13 cannot drive anything below compute capability 7.5, so the backend this
        // card needs depends on the card. Whichever it is, it is downloaded rather than
        // bundled, and its folder goes on the DLL search path before llama.cpp looks for it.
        _cudaRuntime = new CudaRuntimeService(log: _log);
        _cudaFlavour = CudaCatalog.SelectFor(_gpu.Info);

        if (_cudaFlavour is null)
        {
            _log.Warn($"AI cleanup will run on the CPU: {CudaCatalog.ExplainUnsupported(_gpu.Info)}");
        }
        else
        {
            _log.Info($"This GPU needs the {_cudaFlavour.Id} build of llama.cpp " +
                      $"(compute capability {_gpu.Info!.ComputeCapabilityText}).");
            NativeLibraryLoader.AddSearchDirectory(_cudaRuntime.DirectoryFor(_cudaFlavour), _log);

            // Speech goes on the GPU only when there is room for it alongside the cleanup
            // model. Below the threshold the int8 model on the CPU is both faster and safer,
            // unless the user has explicitly asked to try anyway.
            var preference = _settings.GpuSpeechEnabled;
            var forced = preference == true && !CudaCatalog.SupportsGpuSpeech(_gpu.Info);
            _gpuSpeech = CudaCatalog.ShouldUseGpuSpeech(_gpu.Info, preference);

            if (_gpuSpeech && forced)
            {
                _log.Warn($"Speech-to-text is being forced onto the GPU by setting, on a card " +
                          $"with {_gpu.Info!.TotalMemoryMiB} MiB of VRAM against the " +
                          $"{CudaCatalog.GpuSpeechVramThresholdMiB} MiB this normally wants. If " +
                          "AI cleanup becomes slow, this is the first thing to turn back off.");
            }
            else if (_gpuSpeech)
            {
                _log.Info($"{_gpu.Info!.TotalMemoryMiB} MiB of VRAM: speech-to-text will use the GPU too.");
            }
            else if (preference == true)
            {
                // Asked for, but the architecture has no speech runtime - say so rather than
                // leaving a setting that looks on and does nothing.
                _log.Warn("Speech-to-text cannot use the GPU on this card whatever the setting: " +
                          $"there is no CUDA speech runtime for compute capability " +
                          $"{_gpu.Info!.ComputeCapabilityText}.");
            }
            else if (preference == false)
            {
                // Turned off deliberately on a card that has room - most likely to keep the
                // VRAM free for something else. Say so, or the log looks like a fault.
                _log.Info("Speech-to-text is on the CPU because the setting is switched off, " +
                          $"though this card's {_gpu.Info!.TotalMemoryMiB} MiB of VRAM has room " +
                          "for it.");
            }
            else
            {
                // Say which it is, so "running on cpu" further down does not read as a fault.
                _log.Info($"Speech-to-text stays on the CPU: {_gpu.Info!.TotalMemoryMiB} MiB of " +
                          $"VRAM is under the {CudaCatalog.GpuSpeechVramThresholdMiB} MiB needed " +
                          "to hold the full-precision model alongside the cleanup model.");
            }

            if (_gpuSpeech)
            {
                NativeLibraryLoader.AddSearchDirectory(_cudaRuntime.SpeechDirectoryFor(_cudaFlavour), _log);
            }
        }

        _audio = new AudioCaptureService(_log);
        _cues = new SoundCueService(_log) { Enabled = _settings.SoundCuesEnabled };
        _overlay = new OverlayController();
        _tray = new TrayIconController(_log);
        _hook = new KeyboardHook(_log);
        _machine = new HotkeyStateMachine(_settings.Hotkey, _settings.HandsFreeMax);
        _hotkeyVirtualKey = VirtualKeys.Resolve(_settings.Hotkey.Key, VirtualKeys.RightControl);

        _asr = _gpuSpeech && _cudaFlavour is not null
            ? new ParakeetService(
                Path.Combine(AppPaths.ModelsDirectory, ModelCatalog.ParakeetGpu.FolderName),
                log: _log)
            {
                CudaNativeDirectory = _cudaRuntime.SpeechDirectoryFor(_cudaFlavour),
            }
            : new ParakeetService(preferCuda: false, log: _log);
        _llm = _gpu.SupportsLlmCleanup ? new LlmCleanupService(log: _log) : null;
        if (_llm is not null && _cudaFlavour is not null)
        {
            _llm.CudaDirectory = _cudaRuntime.DirectoryFor(_cudaFlavour);
        }
        _pipeline = new DictationPipeline(_asr, new PasteService(_log), () => _settings, _llm, _log);

        WarnIfSavedMicrophoneIsMissing();
        WireEvents();

        // 5. Models: download anything missing before the app becomes usable.
        if (!EnsureModelsPresent())
        {
            return false;
        }

        // 6. Load models in the background; the hotkey arms itself once Parakeet is ready.
        _hook.Configure(_settings.Hotkey.Key, _settings.CancelKey);
        _hook.Start();
        _ = Task.Run(LoadModels);

        RefreshTray();

        if (_settingsService.CorruptBackupPath is { } backup)
        {
            _tray.ShowBalloon(
                "VoxKey settings were reset",
                $"The old settings file could not be read and was kept as {Path.GetFileName(backup)}.");
        }

        return true;
    }

    public void ShowSettings()
    {
        _settingsViewModel ??= new SettingsViewModel(
            _settings, _settingsService, _audio, _theme, _startWithWindows,
            _cues, _state, _gpu, OnLlmToggled, _log);

        _settingsWindow ??= new SettingsWindow(_settingsViewModel, _theme);
        _settingsWindow.ShowOrActivate();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _tickTimer.Stop();

        // Everything owned by the UI thread is disposed here, before the await below.
        //
        // This runs on the UI thread, but the continuation after an awaited
        // ConfigureAwait(false) does not, and a DispatcherObject disposed from a thread-pool
        // thread throws ("the calling thread cannot access this object"). That is what used
        // to happen on quit: _overlay.Dispose() closes a Window and _tray.Dispose() disposes
        // a TaskbarIcon, both of them DispatcherObjects. Marshalling back is not an option
        // either, because App.OnExit blocks the UI thread waiting on this task, so a
        // Dispatcher.Invoke would deadlock. Disposing them first costs nothing: _disposed is
        // already set, and every callback that could touch them is posted through the
        // dispatcher, which is shutting down.
        _hook?.Dispose();
        _overlay?.Dispose();
        _tray?.Dispose();
        _theme?.Dispose();
        _settingsViewModel?.Dispose();

        if (_pipeline is not null)
        {
            await _pipeline.DisposeAsync().ConfigureAwait(false);
        }

        _audio?.Dispose();
        _asr?.Dispose();
        _llm?.Dispose();
        _cues?.Dispose();

        _log.Info("VoxKey stopped.");
        _log.Dispose();
    }

    private static TimeSpan Now() => TimeSpan.FromMilliseconds(Environment.TickCount64);

    private void WireEvents()
    {
        _hook.KeyEvent += input =>
            Application.Current.Dispatcher.BeginInvoke(() => Feed(input));

        _audio.LevelChanged += level =>
            Application.Current.Dispatcher.BeginInvoke(() => _overlay.SetLevel(level));

        _audio.DeviceLost += reason =>
            Application.Current.Dispatcher.BeginInvoke(() => OnDeviceLost(reason));

        _pipeline.QueueDepthChanged += depth =>
            Application.Current.Dispatcher.BeginInvoke(() => OnQueueDepthChanged(depth));

        _pipeline.Notice += notice =>
            Application.Current.Dispatcher.BeginInvoke(() => OnPipelineNotice(notice));

        _pipeline.JobCompleted += result =>
            Application.Current.Dispatcher.BeginInvoke(() => OnJobCompleted(result));

        _state.PropertyChanged += (_, _) => RefreshTray();

        _tray.OpenSettingsRequested += ShowSettings;
        _tray.CopyLastRequested += CopyLastTranscription;
        _tray.QuitRequested += () => Application.Current.Shutdown();
    }

    // ---------------- Hotkey ----------------

    private void Feed(HotkeyInput input)
    {
        if (!_disposed)
        {
            Apply(_machine.Handle(input));
        }
    }

    /// <summary>
    /// Each pulse first reconciles the machine with the keyboard, then advances its timers.
    /// The reconciliation matters because a key-up is simply never delivered to our hook if
    /// the hotkey is released while an elevated window has focus — without this, the
    /// recording would run until cancelled and the next press would be eaten as a repeat.
    /// </summary>
    private void OnTick()
    {
        if (_disposed)
        {
            return;
        }

        Apply(_machine.SyncHotkeyState(KeyboardInput.IsKeyDown(_hotkeyVirtualKey), Now()));
        Apply(_machine.Handle(HotkeyInput.Tick(Now())));
    }

    private void Apply(HotkeyResponse response)
    {
        if (response.HasCommand)
        {
            Execute(response);
        }

        _state.Recorder = _machine.State;
        _hook.SwallowCancelKey = _state.IsRecording;
        _tickTimer.IsEnabled = _machine.NeedsTicks;
    }

    private void Execute(HotkeyResponse response)
    {
        switch (response.Command)
        {
            case HotkeyCommand.BeginArmedCapture:
                if (_asr.Status != ModelStatus.Ready)
                {
                    return; // Nothing is recorded until Parakeet is up (spec §6.9).
                }

                _recordingStartedUtc = DateTime.UtcNow;
                _audio.StartRecording(_settings.InputDeviceId);
                break;

            case HotkeyCommand.DiscardArmed:
                _audio.StopRecordingAndDiscard();
                break;

            case HotkeyCommand.PromoteToRecording:
                if (_asr.Status != ModelStatus.Ready)
                {
                    _overlay.Flash(OverlayState.Error, "Loading models…");
                    _machine.ForceIdle();
                    return;
                }

                _cues.PlayStart();
                _overlay.BeginRecording(RecordingMode.Hold);
                break;

            case HotkeyCommand.BeginHandsFree:
                if (_asr.Status != ModelStatus.Ready)
                {
                    _overlay.Flash(OverlayState.Error, "Loading models…");
                    _machine.ForceIdle();
                    return;
                }

                // The mic is already open from the second tap; just reset the buffer.
                _recordingStartedUtc = DateTime.UtcNow;
                _audio.RestartRecordingBuffer();
                _cues.PlayStart();
                _overlay.BeginRecording(RecordingMode.HandsFree);
                break;

            case HotkeyCommand.StopAndSubmit:
                Submit(response.Mode);
                break;

            case HotkeyCommand.DiscardRecording:
                // A shortcut landed mid-recording: bin it silently, no stop cue (spec §3.4).
                _audio.StopRecordingAndDiscard();
                _overlay.EndRecording();
                break;

            case HotkeyCommand.CancelRecording:
                _audio.StopRecordingAndDiscard();
                _cues.PlayStop();
                _overlay.EndRecording();
                break;
        }
    }

    private void Submit(RecordingMode mode)
    {
        var samples = _audio.StopRecordingAndTake();
        _cues.PlayStop();
        _overlay.EndRecording();

        if (samples.Length == 0)
        {
            _overlay.Flash(OverlayState.NothingHeard);
            return;
        }

        _pipeline.Enqueue(new DictationJob(samples, _recordingStartedUtc, DateTime.UtcNow, mode));
    }

    private void OnDeviceLost(string reason)
    {
        _machine.ForceIdle();
        _state.Recorder = RecorderState.Idle;
        _hook.SwallowCancelKey = false;
        _tickTimer.Stop();
        _overlay.EndRecording();
        _overlay.Flash(OverlayState.Error, reason);
    }

    // ---------------- Pipeline ----------------

    private void OnQueueDepthChanged(int depth)
    {
        _state.QueuedJobs = depth;
        _overlay.SetQueuedJobs(depth);
    }

    private void OnPipelineNotice(PipelineNotice notice)
    {
        switch (notice)
        {
            case PipelineNotice.NothingHeard:
                _overlay.Flash(OverlayState.NothingHeard);
                break;
            case PipelineNotice.NoTextField:
                _overlay.Flash(OverlayState.NoTextField);
                break;
            case PipelineNotice.AdminWindow:
                _overlay.Flash(OverlayState.AdminWindow);
                break;
            case PipelineNotice.PasteFailed:
                _overlay.Flash(OverlayState.Error, "Couldn't paste – copied");
                break;
            case PipelineNotice.TranscriptionFailed:
                _overlay.Flash(OverlayState.Error, "Transcription failed");
                break;
        }
    }

    private void OnJobCompleted(DictationResult result)
    {
        _state.LastFinalText = result.FinalText;
        RefreshTray();
    }

    private void CopyLastTranscription()
    {
        if (string.IsNullOrEmpty(_state.LastFinalText))
        {
            return;
        }

        try
        {
            Clipboard.SetText(_state.LastFinalText);
            _log.Info("Last transcription copied to the clipboard.");
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            _log.Warn($"Could not copy the last transcription: {ex.Message}");
        }
    }

    // ---------------- Models ----------------

    private bool EnsureModelsPresent()
    {
        var downloads = new ModelDownloadService(log: _log);
        var wantsLlm = _gpu.SupportsLlmCleanup && _settings.LlmCleanupEnabled;
        var missing = downloads.MissingModels(includeLlm: wantsLlm).ToList();

        // The full-precision model is only worth its 2.4 GB on a card that can run it.
        if (_gpuSpeech && !downloads.IsInstalled(ModelCatalog.ParakeetGpu))
        {
            missing.Add(ModelCatalog.ParakeetGpu);
        }

        // Only worth fetching for a machine that will actually run the LLM on its GPU.
        var needsCudaRuntime = wantsLlm
                               && _cudaFlavour is not null
                               && !_cudaRuntime!.IsInstalled(_cudaFlavour);

        var needsSpeechRuntime = _gpuSpeech
                                 && _cudaFlavour is not null
                                 && !_cudaRuntime!.IsSpeechInstalled(_cudaFlavour);

        if (missing.Count == 0 && !needsCudaRuntime && !needsSpeechRuntime)
        {
            return true;
        }

        _log.Info($"Missing models: {string.Join(", ", missing.Select(m => m.Id))}.");
        _state.Parakeet = ModelStatus.Downloading;

        var window = new DownloadWindow(
            new ModelDownloadViewModel(downloads, missing, _log,
                needsCudaRuntime ? _cudaRuntime : null, _cudaFlavour,
                needsSpeechRuntime ? _cudaRuntime : null),
            _theme);
        window.ShowDialog();

        if (!window.Completed)
        {
            // Cancelling a download the user only triggered by overriding the VRAM gate must
            // not strand them: the override would ask again on every launch, and the app
            // exits before Settings is reachable to turn it back off. Give the setting up
            // instead and carry on with the CPU path, which needs nothing new.
            if (CancelledOnlyTheOptionalGpuSpeechDownload(downloads, wantsLlm))
            {
                _log.Warn("The GPU speech download was cancelled, so the 'Run speech-to-text " +
                          "on the GPU' setting has been turned back off. Speech will run on " +
                          "the CPU; turn it on again in Settings to retry.");

                _settings.GpuSpeechEnabled = false;
                _settingsService.Save(_settings);
                _gpuSpeech = false;

                _state.Parakeet = ModelStatus.NotInstalled;
                return true;
            }

            _log.Info("First-run download was cancelled; exiting.");
            return false;
        }

        _state.Parakeet = ModelStatus.NotInstalled;
        return true;
    }

    /// <summary>
    /// True when everything VoxKey needs to run is already on disk and the only thing the
    /// cancelled dialog was fetching was the optional GPU speech path.
    /// </summary>
    private bool CancelledOnlyTheOptionalGpuSpeechDownload(ModelDownloadService downloads, bool wantsLlm)
    {
        if (!_gpuSpeech || _settings.GpuSpeechEnabled != true)
        {
            return false;
        }

        if (downloads.MissingModels(includeLlm: wantsLlm).Any())
        {
            return false;
        }

        return _cudaFlavour is null || !wantsLlm || _cudaRuntime!.IsInstalled(_cudaFlavour);
    }

    private void LoadModels()
    {
        SetParakeetStatus(ModelStatus.Loading);
        _asr.Load();
        SetParakeetStatus(_asr.Status);

        if (_asr.Status == ModelStatus.Ready)
        {
            _log.Info($"Hotkey is live; Parakeet is running on {_asr.Provider}" +
                      $"{(_asr.RunningOnGpu ? " (in VRAM)" : string.Empty)}.");
        }
        else if (_gpuSpeech)
        {
            // The GPU attempt failed; the int8 model on the CPU is the dependable fallback.
            _log.Warn("GPU speech-to-text did not load; falling back to the CPU model.");
            _asr.Dispose();
            _asr = new ParakeetService(preferCuda: false, log: _log);
            _asr.Load();
            SetParakeetStatus(_asr.Status);
        }

        if (_llm is null || !_settings.LlmCleanupEnabled)
        {
            return;
        }

        SetLlmStatus(ModelStatus.Loading);
        _llm.Load();
        SetLlmStatus(_llm.Status);
    }

    private void OnLlmToggled(bool enabled)
    {
        if (_llm is null)
        {
            return;
        }

        if (!enabled)
        {
            // Unloading here is the point of the toggle: it gives the VRAM back.
            _llm.Unload();
            SetLlmStatus(_llm.Status);
            return;
        }

        _ = Task.Run(() =>
        {
            SetLlmStatus(ModelStatus.Loading);
            _llm.Load();
            SetLlmStatus(_llm.Status);
        });
    }

    private void SetParakeetStatus(ModelStatus status) =>
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            _state.Parakeet = status;

            // Only true once the model is loaded and verified to be in VRAM; a GPU attempt
            // that silently fell back to the CPU reports false, which is the case worth
            // seeing in Settings.
            _state.ParakeetOnGpu = status == ModelStatus.Ready && _asr.RunningOnGpu;

            _settingsViewModel?.RefreshStatus();
        });

    private void SetLlmStatus(ModelStatus status) =>
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            _state.Llm = status;
            _settingsViewModel?.RefreshStatus();
        });

    private void WarnIfSavedMicrophoneIsMissing()
    {
        if (_settings.InputDeviceId is null || _audio.DeviceExists(_settings.InputDeviceId))
        {
            return;
        }

        _log.Warn("The saved microphone is not available; falling back to the system default.");
        _state.StatusNote = "Using default mic (saved mic not found)";
        _settings.InputDeviceId = null;
        _settingsService.Save(_settings);
    }

    private void RefreshTray() => _tray?.Update(_state, _settings, _gpu.SupportsLlmCleanup);
}
