using VoxKey.Core.Models;
using VoxKey.Core.Settings;

namespace VoxKey.Tests;

public sealed class SettingsServiceTests
{
    [Fact]
    public void Load_WithNoFile_WritesDefaults()
    {
        using var dir = new TempDirectory();
        var path = dir.File("settings.json");
        var service = new SettingsService(path);

        var settings = service.Load();

        Assert.True(File.Exists(path));
        Assert.Equal(AppSettings.CurrentSchemaVersion, settings.SchemaVersion);
        Assert.Null(settings.InputDeviceId);
        Assert.Equal("RightCtrl", settings.Hotkey.Key);
        Assert.Equal(250, settings.Hotkey.HoldThresholdMs);
        Assert.Equal(350, settings.Hotkey.DoubleTapWindowMs);
        Assert.Equal(300, settings.HandsFreeMaxSeconds);
        Assert.True(settings.RulesCleanupEnabled);
        Assert.True(settings.LlmCleanupEnabled);
        Assert.Equal(CleanupLevel.Light, settings.CleanupLevel);
        Assert.Equal(AppTheme.FollowWindows, settings.Theme);
        // Off by default: see AppSettings.StartWithWindows. The registry wins on load, so a
        // default of true was unreachable on a fresh install as well as unwanted.
        Assert.False(settings.StartWithWindows);
        Assert.True(settings.SoundCuesEnabled);

        // Null by default: the VRAM gate decides until someone says otherwise either way.
        Assert.Null(settings.GpuSpeechEnabled);
        Assert.Empty(settings.CustomVocabulary);
    }

    [Fact]
    public void SaveThenLoad_RoundTripsEveryField()
    {
        using var dir = new TempDirectory();
        var service = new SettingsService(dir.File("settings.json"));

        var written = new AppSettings
        {
            InputDeviceId = "{0.0.1.00000000}.{abc}",
            CancelKey = "Escape",
            HandsFreeMaxSeconds = 120,
            RulesCleanupEnabled = false,
            LlmCleanupEnabled = false,
            CleanupLevel = CleanupLevel.Medium,
            CustomVocabulary = ["SnakeDoc", "Firestore"],
            Theme = AppTheme.Dark,
            StartWithWindows = false,
            SoundCuesEnabled = false,
            GpuSpeechEnabled = true,
        };
        written.Hotkey.HoldThresholdMs = 300;

        service.Save(written);
        var read = service.Load();

        Assert.Equal("{0.0.1.00000000}.{abc}", read.InputDeviceId);
        Assert.Equal(120, read.HandsFreeMaxSeconds);
        Assert.False(read.RulesCleanupEnabled);
        Assert.False(read.LlmCleanupEnabled);
        Assert.Equal(CleanupLevel.Medium, read.CleanupLevel);
        Assert.Equal(["SnakeDoc", "Firestore"], read.CustomVocabulary);
        Assert.Equal(AppTheme.Dark, read.Theme);
        Assert.False(read.StartWithWindows);
        Assert.False(read.SoundCuesEnabled);
        Assert.True(read.GpuSpeechEnabled);
        Assert.Equal(300, read.Hotkey.HoldThresholdMs);
    }

    [Fact]
    public void Save_WritesCamelCaseAndStringEnums()
    {
        using var dir = new TempDirectory();
        var path = dir.File("settings.json");
        new SettingsService(path).Save(new AppSettings { Theme = AppTheme.Light });

        var json = File.ReadAllText(path);

        Assert.Contains("\"schemaVersion\": 1", json);
        Assert.Contains("\"theme\": \"Light\"", json);
        Assert.Contains("\"holdThresholdMs\": 250", json);
        Assert.DoesNotContain("\"Theme\":", json);
    }

    [Fact]
    public void Load_WithCorruptFile_QuarantinesItAndResets()
    {
        using var dir = new TempDirectory();
        var path = dir.File("settings.json");
        File.WriteAllText(path, "{ this is not json");
        var service = new SettingsService(path);

        var settings = service.Load();

        Assert.NotNull(service.CorruptBackupPath);
        Assert.True(File.Exists(service.CorruptBackupPath));
        Assert.StartsWith("settings.corrupt-", Path.GetFileName(service.CorruptBackupPath!));
        Assert.Equal(AppTheme.FollowWindows, settings.Theme);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Load_IgnoresCommentsAndUnknownFields()
    {
        using var dir = new TempDirectory();
        var path = dir.File("settings.json");
        File.WriteAllText(path, """
            {
              // a hand-written comment
              "schemaVersion": 1,
              "theme": "Dark",
              "somethingFromTheFuture": 42
            }
            """);

        var settings = new SettingsService(path).Load();

        Assert.Equal(AppTheme.Dark, settings.Theme);
    }

    [Fact]
    public void Load_WithOutOfRangeValues_ClampsThem()
    {
        using var dir = new TempDirectory();
        var path = dir.File("settings.json");
        File.WriteAllText(path, """
            {
              "schemaVersion": 1,
              "handsFreeMaxSeconds": 999999,
              "hotkey": { "key": "   ", "holdThresholdMs": 0, "doubleTapWindowMs": 99999 }
            }
            """);

        var settings = new SettingsService(path).Load();

        Assert.Equal(3600, settings.HandsFreeMaxSeconds);
        Assert.Equal("RightCtrl", settings.Hotkey.Key);
        Assert.Equal(50, settings.Hotkey.HoldThresholdMs);
        Assert.Equal(2000, settings.Hotkey.DoubleTapWindowMs);
    }

    [Fact]
    public void Save_IsAtomic_LeavingNoTempFileBehind()
    {
        using var dir = new TempDirectory();
        var path = dir.File("settings.json");
        var service = new SettingsService(path);

        service.Save(new AppSettings());
        service.Save(new AppSettings { Theme = AppTheme.Dark });

        Assert.False(File.Exists(path + ".tmp"));
        Assert.Equal(AppTheme.Dark, service.Load().Theme);
    }

    [Fact]
    public void Load_WithNewerSchema_KeepsReadingIt()
    {
        using var dir = new TempDirectory();
        var path = dir.File("settings.json");
        File.WriteAllText(path, """{ "schemaVersion": 99, "theme": "Light" }""");

        var settings = new SettingsService(path).Load();

        Assert.Equal(AppTheme.Light, settings.Theme);
    }
}

public sealed class VocabularyNormalisationTests
{
    [Fact]
    public void TrimsAndDropsBlanks()
    {
        Assert.Equal(["SnakeDoc"], AppSettings.NormaliseVocabulary(["  SnakeDoc  ", "   ", ""]));
    }

    [Fact]
    public void DedupesCaseInsensitivelyKeepingFirstSpelling()
    {
        Assert.Equal(["SnakeDoc", "Firestore"], AppSettings.NormaliseVocabulary(["SnakeDoc", "snakedoc", "Firestore", "SNAKEDOC"]));
    }

    [Fact]
    public void TruncatesOverlongEntries()
    {
        var long65 = new string('a', 65);

        var result = AppSettings.NormaliseVocabulary([long65]);

        Assert.Equal(AppSettings.MaxVocabularyItemLength, result[0].Length);
    }

    [Fact]
    public void CapsTheListAt200()
    {
        var many = Enumerable.Range(0, 250).Select(i => $"word{i}");

        Assert.Equal(AppSettings.MaxVocabularyItems, AppSettings.NormaliseVocabulary(many).Count);
    }

    [Fact]
    public void HandlesNull() => Assert.Empty(AppSettings.NormaliseVocabulary(null));

    [Fact]
    public void Clone_CarriesTheGpuSpeechChoice()
    {
        // Settings are cloned before the Settings window edits them, so a field missed here
        // silently reverts the moment the user opens that window.
        Assert.True(new AppSettings { GpuSpeechEnabled = true }.Clone().GpuSpeechEnabled);
        Assert.False(new AppSettings { GpuSpeechEnabled = false }.Clone().GpuSpeechEnabled);
        Assert.Null(new AppSettings().Clone().GpuSpeechEnabled);
    }

    [Theory]
    [InlineData(true, true)]
    // The old boolean could only mean "force on", so false carried no choice and must stay
    // null - not become an explicit "off" that would override the gate on a big card.
    [InlineData(false, null)]
    public void Normalise_FoldsInTheOldForceGpuSpeechFlag(bool legacy, bool? expected)
    {
        var settings = new AppSettings { LegacyForceGpuSpeech = legacy };

        settings.Normalise();

        Assert.Equal(expected, settings.GpuSpeechEnabled);
        Assert.Null(settings.LegacyForceGpuSpeech);
    }

    [Fact]
    public void Normalise_DoesNotLetTheOldFlagOverrideAnExplicitChoice()
    {
        var settings = new AppSettings { GpuSpeechEnabled = false, LegacyForceGpuSpeech = true };

        settings.Normalise();

        Assert.False(settings.GpuSpeechEnabled);
    }
}
