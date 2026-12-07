using System.Text.Json.Serialization;
using VoxKey.Core.Models;

namespace VoxKey.Core.Settings;

/// <summary>
/// Everything persisted to %AppData%\VoxKey\settings.json (spec §5.1).
/// Defaults here are the defaults a fresh install gets.
/// </summary>
public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 1;

    public const int MaxVocabularyItems = 200;
    public const int MaxVocabularyItemLength = 64;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>WASAPI endpoint ID, or null for the system default device.</summary>
    public string? InputDeviceId { get; set; }

    public HotkeySettings Hotkey { get; set; } = new();

    public string CancelKey { get; set; } = "Escape";

    public int HandsFreeMaxSeconds { get; set; } = 300;

    public bool RulesCleanupEnabled { get; set; } = true;

    /// <summary>Forced off, and disabled in the UI, when the GPU has under 6 GB of VRAM.</summary>
    public bool LlmCleanupEnabled { get; set; } = true;

    public CleanupLevel CleanupLevel { get; set; } = CleanupLevel.Light;

    public List<string> CustomVocabulary { get; set; } = [];

    public AppTheme Theme { get; set; } = AppTheme.FollowWindows;

    /// <summary>
    /// Mirrors the HKCU Run value; the registry is the source of truth on load.
    ///
    /// Off by default. A dictation app that installs itself into every login without being
    /// asked is the kind of thing people resent, and the old default of <c>true</c> could
    /// never take effect anyway: <see cref="Startup.StartWithWindows.Reconcile(bool)"/> lets the
    /// registry win, and on a fresh install there is no Run value, so the first launch read
    /// the absent key as "the user turned it off" and persisted false. The default now says
    /// what the app actually does. Turn it on in Settings.
    /// </summary>
    public bool StartWithWindows { get; set; }

    public bool SoundCuesEnabled { get; set; } = true;

    /// <summary>
    /// Whether speech-to-text runs on the GPU, overriding the VRAM gate in either direction:
    /// true puts it there on a card judged too small, false keeps it off a card with room to
    /// spare (whose VRAM the user may want for something else). Null, the default, leaves the
    /// decision to <c>CudaCatalog.SupportsGpuSpeech</c>. Read only at startup, and ignored
    /// entirely by a card whose architecture has no CUDA speech runtime.
    /// </summary>
    public bool? GpuSpeechEnabled { get; set; }

    /// <summary>
    /// The boolean this replaced, which could only force GPU speech *on*. Kept so a settings
    /// file that has it does not silently lose the choice; <see cref="Normalise"/> folds it in.
    /// </summary>
    [JsonPropertyName("forceGpuSpeech")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyForceGpuSpeech { get; set; }

    [JsonIgnore]
    public TimeSpan HandsFreeMax => TimeSpan.FromSeconds(HandsFreeMaxSeconds);

    public AppSettings Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        InputDeviceId = InputDeviceId,
        Hotkey = Hotkey.Clone(),
        CancelKey = CancelKey,
        HandsFreeMaxSeconds = HandsFreeMaxSeconds,
        RulesCleanupEnabled = RulesCleanupEnabled,
        LlmCleanupEnabled = LlmCleanupEnabled,
        CleanupLevel = CleanupLevel,
        CustomVocabulary = [.. CustomVocabulary],
        Theme = Theme,
        StartWithWindows = StartWithWindows,
        SoundCuesEnabled = SoundCuesEnabled,
        GpuSpeechEnabled = GpuSpeechEnabled,
    };

    /// <summary>
    /// Clamps out-of-range values and tidies the vocabulary list. Called after loading and
    /// before saving, so hand-edited files can't put the app in a bad state.
    /// </summary>
    public void Normalise()
    {
        Hotkey ??= new HotkeySettings();
        Hotkey.Normalise();

        if (string.IsNullOrWhiteSpace(CancelKey))
        {
            CancelKey = "Escape";
        }

        HandsFreeMaxSeconds = Math.Clamp(HandsFreeMaxSeconds, 10, 3600);

        if (!Enum.IsDefined(CleanupLevel))
        {
            CleanupLevel = CleanupLevel.Light;
        }

        if (!Enum.IsDefined(Theme))
        {
            Theme = AppTheme.FollowWindows;
        }

        // A file written before the setting could mean "off" only ever said "force it on".
        if (GpuSpeechEnabled is null && LegacyForceGpuSpeech == true)
        {
            GpuSpeechEnabled = true;
        }

        LegacyForceGpuSpeech = null;

        CustomVocabulary = NormaliseVocabulary(CustomVocabulary);
    }

    /// <summary>
    /// Trims entries, drops blanks, truncates anything over 64 characters, removes
    /// case-insensitive duplicates (keeping the first spelling) and caps the list at 200.
    /// </summary>
    public static List<string> NormaliseVocabulary(IEnumerable<string>? items)
    {
        var result = new List<string>();
        if (items is null)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in items)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var value = raw.Trim();
            if (value.Length > MaxVocabularyItemLength)
            {
                value = value[..MaxVocabularyItemLength].TrimEnd();
            }

            if (value.Length == 0 || !seen.Add(value))
            {
                continue;
            }

            result.Add(value);
            if (result.Count == MaxVocabularyItems)
            {
                break;
            }
        }

        return result;
    }
}
