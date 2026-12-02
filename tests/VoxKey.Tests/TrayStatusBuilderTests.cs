using VoxKey.Core.Models;
using VoxKey.Core.Settings;
using VoxKey.Core.Tray;

namespace VoxKey.Tests;

public sealed class TrayStatusBuilderTests
{
    private static AppState Ready() => new() { Parakeet = ModelStatus.Ready, Llm = ModelStatus.Ready };

    [Fact]
    public void ReadyStateNamesTheHotkey()
    {
        var status = TrayStatusBuilder.Build(Ready(), new AppSettings(), llmAvailable: true);

        Assert.Equal("● Ready — hold Right Ctrl to dictate", status.Text);
        Assert.Equal(TrayIconVariant.Idle, status.Icon);
    }

    [Fact]
    public void RecordingBeatsEverythingButErrors()
    {
        var state = Ready();
        state.Recorder = RecorderState.Recording;
        state.QueuedJobs = 2;

        var status = TrayStatusBuilder.Build(state, new AppSettings(), llmAvailable: true);

        Assert.Equal("Recording", status.Text);
        Assert.Equal(TrayIconVariant.Recording, status.Icon);
    }

    [Fact]
    public void HandsFreeSaysSo()
    {
        var state = Ready();
        state.Recorder = RecorderState.HandsFree;

        Assert.Equal("Recording (hands-free)", TrayStatusBuilder.Build(state, new AppSettings(), true).Text);
    }

    [Fact]
    public void AModelErrorWinsOverRecording()
    {
        var state = Ready();
        state.Recorder = RecorderState.Recording;
        state.Parakeet = ModelStatus.Error;

        var status = TrayStatusBuilder.Build(state, new AppSettings(), llmAvailable: true);

        Assert.Equal("Error – see Settings", status.Text);
        Assert.Equal(TrayIconVariant.Error, status.Icon);
    }

    [Fact]
    public void LoadingIsReportedBeforeReady()
    {
        var state = new AppState { Parakeet = ModelStatus.Loading };

        Assert.Equal("Loading models…", TrayStatusBuilder.Build(state, new AppSettings(), true).Text);
    }

    [Fact]
    public void DownloadingIsItsOwnMessage()
    {
        var state = new AppState { Parakeet = ModelStatus.Downloading };

        Assert.Equal("Downloading models…", TrayStatusBuilder.Build(state, new AppSettings(), true).Text);
    }

    [Theory]
    [InlineData(1, "Tidying…")]
    [InlineData(3, "Tidying… (3 queued)")]
    public void QueuedJobsAreCounted(int queued, string expected)
    {
        var state = Ready();
        state.QueuedJobs = queued;

        Assert.Equal(expected, TrayStatusBuilder.Build(state, new AppSettings(), true).Text);
    }

    [Fact]
    public void AiCleanupOffIsAppendedWhenDisabled()
    {
        var settings = new AppSettings { LlmCleanupEnabled = false };

        var status = TrayStatusBuilder.Build(Ready(), settings, llmAvailable: true);

        Assert.Equal("● Ready — hold Right Ctrl to dictate · AI cleanup off", status.Text);
    }

    [Fact]
    public void AiCleanupOffIsAppendedWhenTheGpuCannotRunIt()
    {
        var status = TrayStatusBuilder.Build(Ready(), new AppSettings(), llmAvailable: false);

        Assert.Contains("AI cleanup off", status.Text);
    }

    [Fact]
    public void TheMicFallbackNoteIsAppended()
    {
        var state = Ready();
        state.StatusNote = "Using default mic (saved mic not found)";

        var status = TrayStatusBuilder.Build(state, new AppSettings(), llmAvailable: true);

        Assert.Equal("● Ready — hold Right Ctrl to dictate · Using default mic (saved mic not found)", status.Text);
    }

    [Fact]
    public void BothNotesAppearTogether()
    {
        var state = Ready();
        state.StatusNote = "Using default mic (saved mic not found)";
        var settings = new AppSettings { LlmCleanupEnabled = false };

        var status = TrayStatusBuilder.Build(state, settings, llmAvailable: true);

        Assert.Equal(
            "● Ready — hold Right Ctrl to dictate · AI cleanup off · Using default mic (saved mic not found)",
            status.Text);
    }

    [Theory]
    [InlineData("RightCtrl", "Right Ctrl")]
    [InlineData("LeftAlt", "Left Alt")]
    [InlineData("F13", "F13")]
    public void HotkeyNamesAreHumanReadable(string key, string expected)
    {
        Assert.Equal(expected, TrayStatusBuilder.FriendlyHotkeyName(key));
    }
}
