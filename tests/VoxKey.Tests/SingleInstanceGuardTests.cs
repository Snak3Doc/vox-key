using VoxKey.Core.Startup;

namespace VoxKey.Tests;

public sealed class SingleInstanceGuardTests
{
    private static string UniqueName() => "VoxKeyTest-" + Guid.NewGuid().ToString("N");

    [Fact]
    public void FirstInstanceAcquires_SecondDoesNot()
    {
        var name = UniqueName();

        Assert.True(SingleInstanceGuard.TryAcquire(name, null, out var first));
        using (first)
        {
            Assert.NotNull(first);
            Assert.False(SingleInstanceGuard.TryAcquire(name, null, out var second));
            Assert.Null(second);
        }
    }

    [Fact]
    public void AfterTheFirstInstanceExits_TheNameIsFreeAgain()
    {
        var name = UniqueName();

        Assert.True(SingleInstanceGuard.TryAcquire(name, null, out var first));
        first!.Dispose();

        Assert.True(SingleInstanceGuard.TryAcquire(name, null, out var second));
        second!.Dispose();
    }

    [Fact]
    public async Task SignallingTheRunningInstance_RaisesOpenSettings()
    {
        var name = UniqueName();
        Assert.True(SingleInstanceGuard.TryAcquire(name, null, out var guard));
        using var owner = guard!;

        var signalled = new TaskCompletionSource();
        owner.OpenSettingsRequested += () => signalled.TrySetResult();
        owner.StartListening();

        Assert.True(SingleInstanceGuard.SignalExistingInstance(name, TimeSpan.FromSeconds(5)));

        var finished = await Task.WhenAny(
            signalled.Task,
            Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Same(signalled.Task, finished);
    }

    [Fact]
    public void SignallingWhenNobodyIsListening_ReturnsFalse()
    {
        Assert.False(SingleInstanceGuard.SignalExistingInstance(UniqueName(), TimeSpan.FromMilliseconds(300)));
    }
}
