using System.ComponentModel;
using VoxKey.Core.Models;

namespace VoxKey.Tests;

public sealed class AppStateTests
{
    private static List<string?> Watch(AppState state)
    {
        var raised = new List<string?>();
        ((INotifyPropertyChanged)state).PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        return raised;
    }

    [Fact]
    public void ParakeetOnGpuDefaultsToFalse()
    {
        // Nothing is on the GPU until a load has been verified to put it there.
        Assert.False(new AppState().ParakeetOnGpu);
    }

    [Fact]
    public void ParakeetOnGpuNotifies()
    {
        // Settings reads this to say whether speech really ended up in VRAM; without the
        // notification the window would keep showing whatever it was opened with.
        var state = new AppState();
        var raised = Watch(state);

        state.ParakeetOnGpu = true;

        Assert.Contains(nameof(AppState.ParakeetOnGpu), raised);
    }

    [Fact]
    public void SettingParakeetOnGpuToTheSameValueIsQuiet()
    {
        var state = new AppState { ParakeetOnGpu = true };
        var raised = Watch(state);

        state.ParakeetOnGpu = true;

        Assert.Empty(raised);
    }

    [Fact]
    public void ParakeetStatusAndItsProcessorAreIndependent()
    {
        // A GPU attempt that silently fell back is Ready *and* not on the GPU - the exact
        // combination the Settings text exists to surface, so it has to be representable.
        var state = new AppState { Parakeet = ModelStatus.Ready, ParakeetOnGpu = false };

        Assert.Equal(ModelStatus.Ready, state.Parakeet);
        Assert.False(state.ParakeetOnGpu);
    }
}
