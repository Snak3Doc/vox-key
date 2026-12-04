using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using VoxKey.App.Services;
using VoxKey.Core.Audio;
using VoxKey.Core.Downloads;
using VoxKey.Core.Gpu;
using VoxKey.Core.Logging;
using VoxKey.Core.Models;
using VoxKey.Core.Settings;
using VoxKey.Core.Startup;
using VoxKey.Core.Tray;

namespace VoxKey.App.ViewModels;

/// <summary>One entry in the cleanup-level dropdown; Medium is visible but not selectable in v1.</summary>
public sealed record CleanupLevelOption(CleanupLevel Value, string Display, bool IsEnabled)
{
    public override string ToString() => Display;
}

public sealed record ThemeOption(AppTheme Value, string Display)
{
    public override string ToString() => Display;
}

/// <summary>
/// Backs the Settings window (spec §9.3). Every change is applied and persisted immediately —
/// there is no Save button — and the window only hides when closed.
/// </summary>
public sealed class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _settings;
    private readonly SettingsService _settingsService;
    private readonly AudioCaptureService _audio;
    private readonly ThemeService _theme;
    private readonly StartWithWindows _startWithWindows;
    private readonly SoundCueService _cues;
    private readonly AppState _state;
    private readonly GpuDetectionResult _gpu;
    private readonly IAppLog _log;
    private readonly Action<bool> _onLlmToggled;

    private AudioDeviceInfo _selectedDevice = AudioDeviceInfo.SystemDefault;
    private CleanupLevelOption _selectedCleanupLevel;
    private ThemeOption _selectedTheme;
    private double _level;
    private string _newVocabularyWord = string.Empty;
    private bool _monitoring;
    private bool _applying;
    private bool _gpuSpeechChangedThisSession;
    private bool _disposed;

    public SettingsViewModel(
        AppSettings settings,
        SettingsService settingsService,
        AudioCaptureService audio,
        ThemeService theme,
        StartWithWindows startWithWindows,
        SoundCueService cues,
        AppState state,
        GpuDetectionResult gpu,
        Action<bool> onLlmToggled,
        IAppLog? log = null)
    {
        _settings = settings;
        _settingsService = settingsService;
        _audio = audio;
        _theme = theme;
        _startWithWindows = startWithWindows;
        _cues = cues;
        _state = state;
        _gpu = gpu;
        _onLlmToggled = onLlmToggled;
        _log = log ?? NullLog.Instance;

        CleanupLevels =
        [
            new CleanupLevelOption(CleanupLevel.Light, "Light", true),
            new CleanupLevelOption(CleanupLevel.Medium, "Medium (coming later)", false),
        ];

        Themes =
        [
            new ThemeOption(AppTheme.FollowWindows, "Follow Windows"),
            new ThemeOption(AppTheme.Light, "Light"),
            new ThemeOption(AppTheme.Dark, "Dark"),
        ];

        _selectedCleanupLevel = CleanupLevels.First(option => option.Value == settings.CleanupLevel);
        _selectedTheme = Themes.First(option => option.Value == settings.Theme);

        Vocabulary = new ObservableCollection<string>(settings.CustomVocabulary);
        AddVocabularyCommand = new RelayCommand(_ => AddVocabularyWord(), _ => CanAddVocabularyWord);
        RemoveVocabularyCommand = new RelayCommand(word => RemoveVocabularyWord(word as string));

        RefreshDevices();

        _audio.DevicesChanged += OnDevicesChanged;
        _audio.LevelChanged += OnLevelChanged;
        _state.PropertyChanged += (_, _) => Dispatch(() => Raise(nameof(StatusFooter)));
    }

    public ObservableCollection<AudioDeviceInfo> Devices { get; } = [];

    public IReadOnlyList<CleanupLevelOption> CleanupLevels { get; }

    public IReadOnlyList<ThemeOption> Themes { get; }

    public ObservableCollection<string> Vocabulary { get; }

    public ICommand AddVocabularyCommand { get; }

    public ICommand RemoveVocabularyCommand { get; }

    // ---------------- Microphone ----------------

    public AudioDeviceInfo SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (!Set(ref _selectedDevice, value) || _applying)
            {
                return;
            }

            _settings.InputDeviceId = value?.Id;
            Persist();
            _audio.ChangeDevice(_settings.InputDeviceId);

            if (_monitoring)
            {
                _audio.StartMonitoring(_settings.InputDeviceId);
            }
        }
    }

    /// <summary>0–1 microphone level for the test meter.</summary>
    public double Level
    {
        get => _level;
        private set => Set(ref _level, value);
    }

    public string MicrophoneHelperText =>
        "VoxKey records only while you hold the hotkey. The meter below is live while this window is open.";

    // ---------------- Hotkey ----------------

    public string HotkeyDescription
    {
        get
        {
            var key = TrayStatusBuilder.FriendlyHotkeyName(_settings.Hotkey.Key);
            var cancel = _settings.CancelKey == "Escape" ? "Esc" : _settings.CancelKey;
            return $"Hold {key} to talk · Double-tap for hands-free · {cancel} cancels";
        }
    }

    public string HotkeyNote => "Read-only in v1.";

    // ---------------- Cleanup ----------------

    public bool RulesCleanupEnabled
    {
        get => _settings.RulesCleanupEnabled;
        set
        {
            if (_settings.RulesCleanupEnabled == value)
            {
                return;
            }

            _settings.RulesCleanupEnabled = value;
            Persist();
            Raise();
        }
    }

    public bool LlmCleanupEnabled
    {
        get => _settings.LlmCleanupEnabled && LlmAvailable;
        set
        {
            if (!LlmAvailable || _settings.LlmCleanupEnabled == value)
            {
                return;
            }

            _settings.LlmCleanupEnabled = value;
            Persist();
            Raise();
            Raise(nameof(CleanupHelperText));
            Raise(nameof(StatusFooter));
            Raise(nameof(GpuSpeechHelperText));
            _onLlmToggled(value);
        }
    }

    /// <summary>False when the GPU has under 6 GB, which disables the AI controls entirely.</summary>
    public bool LlmAvailable => _gpu.SupportsLlmCleanup;

    public bool CleanupLevelEnabled => LlmAvailable && LlmCleanupEnabled;

    public CleanupLevelOption SelectedCleanupLevel
    {
        get => _selectedCleanupLevel;
        set
        {
            if (value is null || !value.IsEnabled || !Set(ref _selectedCleanupLevel, value) || _applying)
            {
                return;
            }

            _settings.CleanupLevel = value.Value;
            Persist();
        }
    }

    public string CleanupHelperText
    {
        get
        {
            if (!LlmAvailable)
            {
                return "Needs an NVIDIA GPU with 6 GB+ VRAM.";
            }

            return _state.Llm switch
            {
                ModelStatus.Ready => "The cleanup model is loaded and ready.",
                ModelStatus.Loading => "Loading the cleanup model…",
                ModelStatus.Downloading => "Downloading the cleanup model…",
                ModelStatus.Error => "The cleanup model could not be loaded — see the log.",
                _ when !_settings.LlmCleanupEnabled => "Turn this on to load the cleanup model (about 2.6 GB of VRAM).",
                _ => "The cleanup model is not installed yet.",
            };
        }
    }

    // ---------------- Speech-to-text ----------------

    /// <summary>
    /// Whether the GPU speech path is even possible on this card. False for an architecture
    /// with no CUDA speech runtime, where the setting could only mislead.
    /// </summary>
    public bool GpuSpeechPossible => CudaCatalog.CanRunGpuSpeech(_gpu.Info);

    /// <summary>True when the card clears the VRAM gate on its own, so this is on by default.</summary>
    public bool GpuSpeechAutomatic => CudaCatalog.SupportsGpuSpeech(_gpu.Info);

    /// <summary>
    /// Settable on any card that can run it at all. A card past the gate gets it switched on
    /// by default but can still turn it off — that VRAM may be wanted for a game — and a card
    /// under the gate can turn it on. Only an architecture with no runtime is locked out.
    /// </summary>
    public bool GpuSpeechEnabledSettable => GpuSpeechPossible;

    public bool GpuSpeechEnabled
    {
        get => CudaCatalog.ShouldUseGpuSpeech(_gpu.Info, _settings.GpuSpeechEnabled);
        set
        {
            if (!GpuSpeechPossible || GpuSpeechEnabled == value)
            {
                return;
            }

            // Always store the explicit choice, so "off" on a card past the gate sticks
            // rather than being re-decided by the gate on the next launch.
            _settings.GpuSpeechEnabled = value;
            _gpuSpeechChangedThisSession = true;
            Persist();
            Raise();
            Raise(nameof(GpuSpeechHelperText));
            Raise(nameof(FooterHint));
        }
    }

    /// <summary>
    /// What switching on actually costs, from the catalog rather than a remembered figure —
    /// it differs by backend (the CUDA 12 speech runtime is a good deal larger than 13's).
    /// </summary>
    private string GpuSpeechDownloadText
    {
        get
        {
            var speech = CudaCatalog.SelectFor(_gpu.Info)?.SpeechBytes ?? 0;
            var bytes = ModelCatalog.ParakeetGpu.TotalBytes + speech;

            return $"{bytes / (1024.0 * 1024 * 1024):0.#} GB";
        }
    }

    /// <summary>
    /// Where speech-to-text is actually running right now, or null before it has loaded.
    /// The footer carries this too, but is the first thing to truncate at this window's
    /// width, so this section - which is about exactly this - is where it has to be legible.
    /// </summary>
    private string? RunningOn => _state.Parakeet != ModelStatus.Ready
        ? null
        : _state.ParakeetOnGpu ? "Running on the GPU." : "Running on the CPU.";

    public string GpuSpeechHelperText
    {
        get
        {
            var outlook = CudaCatalog.OutlookFor(_gpu.Info, LlmCleanupEnabled);

            if (outlook == GpuSpeechOutlook.NotPossible)
            {
                return _gpu.Info is null
                    ? "Needs an NVIDIA GPU."
                    : $"No CUDA speech runtime exists for this card (compute capability " +
                      $"{_gpu.Info.ComputeCapabilityText}), so speech-to-text runs on the CPU.";
            }

            var vram = _gpu.Info!.VramText;
            var on = GpuSpeechEnabled;

            if (_gpuSpeechChangedThisSession)
            {
                return on
                    ? "Restart VoxKey to apply. The first run after that downloads about " +
                      $"{GpuSpeechDownloadText} if it has not already."
                    : "Restart VoxKey to apply. Speech will run on the CPU, about 170 ms " +
                      "slower per dictation, and the VRAM stays free.";
            }

            // Asked for, loaded, and not in VRAM: sherpa-onnx fell back and said nothing.
            // Without this, Settings looks identical to a successful run.
            if (on && _state.Parakeet == ModelStatus.Ready && !_state.ParakeetOnGpu)
            {
                return "Switched on, but the model did not end up on the GPU — speech is " +
                       "running on the CPU instead. The log says why; turning this off will " +
                       "stop VoxKey trying on each launch.";
            }

            var lead = RunningOn is { } running ? running + " " : string.Empty;

            if (outlook == GpuSpeechOutlook.Automatic)
            {
                return on
                    ? $"{lead}This card's {vram} of VRAM has room for the full-precision model " +
                      "alongside the cleanup model. Turn it off to keep that VRAM free for " +
                      "something else — speech then runs on the CPU, about 170 ms slower."
                    : $"{lead}Off by your choice, though this card's {vram} has room for it. " +
                      "Turning it on makes speech about 6x faster.";
            }

            if (on)
            {
                return $"{lead}Switched on against the usual {vram} threshold. If AI cleanup " +
                       "becomes slow, this is the first thing to turn back off.";
            }

            var headroom = CudaCatalog.ProjectedHeadroomMiB(_gpu.Info, LlmCleanupEnabled);

            // Same gate, very different advice. A 6 GB card was measured failing badly here;
            // an 8 GB card has more room than the one configuration measured working.
            return outlook switch
            {
                GpuSpeechOutlook.Discouraged =>
                    $"{lead}Not recommended on this card: with {vram} there would be about " +
                    $"{headroom:N0} MB spare once both models are loaded, and AI cleanup was " +
                    "measured going from 0.5 s to 4.9 s with that little room.",

                GpuSpeechOutlook.Uncertain =>
                    $"{lead}Might work — {vram} leaves roughly {headroom:N0} MB spare once both " +
                    "models are loaded, close to the one configuration measured running fine. " +
                    "Worth a try, but watch whether AI cleanup slows down. Downloads about " +
                    $"{GpuSpeechDownloadText}.",

                _ =>
                    $"{lead}Worth trying — {vram} leaves roughly {headroom:N0} MB spare once " +
                    "both models are loaded, more than any setup measured here that ran well. " +
                    "VoxKey does not switch this on by itself below 10 GB only because no card " +
                    "that size has been tested. Speech becomes about 6x faster. Downloads " +
                    $"about {GpuSpeechDownloadText}.",
            };
        }
    }

    // ---------------- Custom vocabulary ----------------

    public string NewVocabularyWord
    {
        get => _newVocabularyWord;
        set
        {
            if (Set(ref _newVocabularyWord, value))
            {
                ((RelayCommand)AddVocabularyCommand).RaiseCanExecuteChanged();
                Raise(nameof(VocabularyValidationMessage));
            }
        }
    }

    public string VocabularyHelperText =>
        $"Names and jargon the AI cleanup should spell exactly. Up to {AppSettings.MaxVocabularyItems} entries. " +
        "They have no effect while AI cleanup is off.";

    public string? VocabularyValidationMessage
    {
        get
        {
            var word = _newVocabularyWord.Trim();
            if (word.Length == 0)
            {
                return null;
            }

            if (word.Length > AppSettings.MaxVocabularyItemLength)
            {
                return $"Keep it to {AppSettings.MaxVocabularyItemLength} characters or fewer.";
            }

            if (Vocabulary.Contains(word, StringComparer.OrdinalIgnoreCase))
            {
                return "That's already in the list.";
            }

            if (Vocabulary.Count >= AppSettings.MaxVocabularyItems)
            {
                return $"The list is full ({AppSettings.MaxVocabularyItems} entries).";
            }

            return null;
        }
    }

    public bool CanAddVocabularyWord =>
        _newVocabularyWord.Trim().Length > 0 && VocabularyValidationMessage is null;

    // ---------------- General ----------------

    public ThemeOption SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (value is null || !Set(ref _selectedTheme, value) || _applying)
            {
                return;
            }

            _settings.Theme = value.Value;
            Persist();
            _theme.Apply(value.Value);
        }
    }

    public bool StartWithWindows
    {
        get => _settings.StartWithWindows;
        set
        {
            if (_settings.StartWithWindows == value)
            {
                return;
            }

            // The registry is the source of truth, so only believe it if the write landed.
            var applied = _startWithWindows.Set(value) ? value : _startWithWindows.IsEnabled();
            _settings.StartWithWindows = applied;
            Persist();
            Raise();
        }
    }

    public bool SoundCuesEnabled
    {
        get => _settings.SoundCuesEnabled;
        set
        {
            if (_settings.SoundCuesEnabled == value)
            {
                return;
            }

            _settings.SoundCuesEnabled = value;
            _cues.Enabled = value;
            Persist();
            Raise();
        }
    }

    // ---------------- Footer ----------------

    public string StatusFooter
    {
        get
        {
            var gpu = _gpu.Info is { } info ? $"{info.Name} · {info.VramText}" : "No GPU detected";
            var llm = !LlmAvailable ? "off (needs 6 GB)"
                : !_settings.LlmCleanupEnabled ? "off"
                : Describe(_state.Llm);

            var parakeet = Describe(_state.Parakeet);
            if (_state.Parakeet == ModelStatus.Ready)
            {
                parakeet += _state.ParakeetOnGpu ? " (GPU)" : " (CPU)";
            }

            return $"{gpu} · Parakeet {parakeet} · AI cleanup {llm}";
        }
    }

    /// <summary>
    /// Every setting but one applies live. GPU speech is read at startup, because switching
    /// it can mean a multi-gigabyte download, so saying "changes apply instantly" while that
    /// one is pending would be a plain untruth.
    /// </summary>
    public string FooterHint => _gpuSpeechChangedThisSession
        ? "Restart VoxKey to apply"
        : "Changes apply instantly";

    /// <summary>Opens the mic for the live test meter while the window is on screen.</summary>
    public void StartLevelMonitoring()
    {
        if (_monitoring)
        {
            return;
        }

        _monitoring = true;
        _audio.StartMonitoring(_settings.InputDeviceId);
    }

    public void StopLevelMonitoring()
    {
        if (!_monitoring)
        {
            return;
        }

        _monitoring = false;
        _audio.StopMonitoring();
        Level = 0;
    }

    /// <summary>Re-reads the device list and keeps the current selection if it still exists.</summary>
    public void RefreshDevices()
    {
        var devices = _audio.GetCaptureDevices();
        var wanted = _settings.InputDeviceId;

        _applying = true;
        try
        {
            Devices.Clear();
            foreach (var device in devices)
            {
                Devices.Add(device);
            }

            SelectedDevice = Devices.FirstOrDefault(device => device.Id == wanted) ?? AudioDeviceInfo.SystemDefault;
        }
        finally
        {
            _applying = false;
        }
    }

    /// <summary>Called when model status changes, so the helper text and footer keep up.</summary>
    public void RefreshStatus()
    {
        Raise(nameof(CleanupHelperText));
        Raise(nameof(GpuSpeechHelperText));
        Raise(nameof(StatusFooter));
        Raise(nameof(LlmCleanupEnabled));
        Raise(nameof(CleanupLevelEnabled));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _audio.DevicesChanged -= OnDevicesChanged;
        _audio.LevelChanged -= OnLevelChanged;
        StopLevelMonitoring();
    }

    private static string Describe(ModelStatus status) => status switch
    {
        ModelStatus.Ready => "✓",
        ModelStatus.Loading => "loading…",
        ModelStatus.Downloading => "downloading…",
        ModelStatus.Error => "error",
        _ => "not installed",
    };

    private void AddVocabularyWord()
    {
        if (!CanAddVocabularyWord)
        {
            return;
        }

        Vocabulary.Add(_newVocabularyWord.Trim());
        NewVocabularyWord = string.Empty;
        SaveVocabulary();
    }

    private void RemoveVocabularyWord(string? word)
    {
        if (word is null || !Vocabulary.Remove(word))
        {
            return;
        }

        SaveVocabulary();
        ((RelayCommand)AddVocabularyCommand).RaiseCanExecuteChanged();
        Raise(nameof(VocabularyValidationMessage));
    }

    private void SaveVocabulary()
    {
        _settings.CustomVocabulary = AppSettings.NormaliseVocabulary(Vocabulary);
        Persist();
    }

    private void OnDevicesChanged() => Dispatch(RefreshDevices);

    private void OnLevelChanged(double level) => Dispatch(() => Level = level);

    private void Persist()
    {
        try
        {
            _settingsService.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("Could not save settings.", ex);
        }
    }

    private static void Dispatch(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }
}
