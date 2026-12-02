using VoxKey.Core.Hotkeys;

namespace VoxKey.Tests;

public sealed class VirtualKeysTests
{
    [Theory]
    [InlineData("RightCtrl", 0xA3)]
    [InlineData("rightctrl", 0xA3)]
    [InlineData("  RightControl  ", 0xA3)]
    [InlineData("Escape", 0x1B)]
    [InlineData("Esc", 0x1B)]
    [InlineData("F13", 0x7C)]
    public void KnownNamesResolve(string name, int expected)
    {
        Assert.Equal((ushort)expected, VirtualKeys.Resolve(name, 0));
        Assert.True(VirtualKeys.IsKnown(name));
    }

    [Theory]
    [InlineData("NotAKey")]
    [InlineData("")]
    [InlineData(null)]
    public void UnknownNamesFallBack(string? name)
    {
        Assert.Equal(VirtualKeys.RightControl, VirtualKeys.Resolve(name, VirtualKeys.RightControl));
        Assert.False(VirtualKeys.IsKnown(name));
    }
}
