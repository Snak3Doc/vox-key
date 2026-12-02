using VoxKey.Core.Gpu;

namespace VoxKey.Tests;

public sealed class GpuInfoTests
{
    private static GpuInfo Info(long vramMiB, int cuda = 12_080) =>
        new("NVIDIA GeForce RTX 3060", vramMiB, cuda, "566.36", 1);

    [Theory]
    [InlineData(12_080, "12.8")]
    [InlineData(12_000, "12.0")]
    [InlineData(13_040, "13.4")]
    [InlineData(0, "unknown")]
    public void CudaVersionIsUnpacked(int packed, string expected)
    {
        Assert.Equal(expected, Info(6144, packed).CudaDriverVersionText);
    }

    [Fact]
    public void VramIsShownInGigabytes()
    {
        Assert.Equal("6 GB", Info(6144).VramText);
        Assert.Equal("11.9 GB", Info(12_188).VramText);
    }

    [Theory]
    [InlineData(5_800, true)]
    [InlineData(6_144, true)]
    [InlineData(5_799, false)]
    [InlineData(4_096, false)]
    public void LlmSupportFollowsTheVramThreshold(long vramMiB, bool expected)
    {
        var result = new GpuDetectionResult(GpuFailure.None, Info(vramMiB), null);

        Assert.Equal(expected, result.SupportsLlmCleanup);
    }

    [Fact]
    public void AFailedDetectionIsNeitherUsableNorLlmCapable()
    {
        var result = new GpuDetectionResult(GpuFailure.NoNvidiaDriver, null, "nvml.dll was not found.");

        Assert.False(result.IsUsable);
        Assert.False(result.SupportsLlmCleanup);
    }
}
