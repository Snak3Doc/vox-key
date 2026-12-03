using VoxKey.Core.Downloads;
using VoxKey.Core.Gpu;

namespace VoxKey.Tests;

public sealed class CudaCatalogTests
{
    private static GpuInfo Card(string name, int major, int minor, long vramMiB = 12_288) =>
        new(name, vramMiB, 12_080, "581.00", 1, major, minor);

    [Theory]
    // Turing and newer: CUDA 13, the smaller backend.
    [InlineData("GeForce RTX 3060", 8, 6, "cuda13")]
    [InlineData("GeForce RTX 2080", 7, 5, "cuda13")]
    [InlineData("GeForce RTX 4090", 8, 9, "cuda13")]
    [InlineData("RTX 5090", 12, 0, "cuda13")]
    // Volta, Pascal, Maxwell: CUDA 13 dropped them, so CUDA 12.
    [InlineData("Titan V", 7, 0, "cuda12")]
    [InlineData("GeForce GTX 1080 Ti", 6, 1, "cuda12")]
    [InlineData("GeForce GTX 1060", 6, 1, "cuda12")]
    [InlineData("GeForce GTX 980", 5, 2, "cuda12")]
    public void TheRightBackendIsChosenForTheArchitecture(string name, int major, int minor, string expected)
    {
        Assert.Equal(expected, CudaCatalog.SelectFor(Card(name, major, minor))?.Id);
    }

    [Theory]
    [InlineData(3, 5)] // Kepler
    [InlineData(2, 0)] // Fermi
    public void CardsOlderThanMaxwellGetNoBackend(int major, int minor)
    {
        Assert.Null(CudaCatalog.SelectFor(Card("ancient", major, minor)));
    }

    [Fact]
    public void AnUnknownArchitectureGetsNoBackend()
    {
        Assert.Null(CudaCatalog.SelectFor(Card("mystery", 0, 0)));
        Assert.Null(CudaCatalog.SelectFor(null));
    }

    [Fact]
    public void ThePascalCaseIsExplainedRatherThanLeftSilent()
    {
        // A GTX 1080 Ti is supported, via CUDA 12 - the explanation is for older cards.
        var message = CudaCatalog.ExplainUnsupported(Card("GeForce GTX 780", 3, 5));

        Assert.Contains("3.5", message);
        Assert.Contains("5.0", message);
    }

    [Fact]
    public void EveryPackageIsPinned()
    {
        foreach (var flavour in CudaCatalog.All)
        {
            foreach (var package in flavour.AllPackages)
            {
                Assert.True(package.Bytes > 0, $"{flavour.Id}/{package.DisplayName} has no size");
                Assert.Equal(64, package.Sha256.Length);
                Assert.StartsWith("https://", package.Url);
                Assert.NotEmpty(package.Libraries);
            }
        }
    }

    [Fact]
    public void CudaTwelveCarriesTheCudaRuntimeAndThirteenDoesNot()
    {
        // CUDA 13 links the runtime statically; 12 imports cudart64_12.dll and would fail
        // to load without it.
        Assert.Contains("cudart64_12.dll", CudaCatalog.Cuda12.AllLibraries);
        Assert.DoesNotContain(CudaCatalog.Cuda13.AllLibraries, name => name.StartsWith("cudart"));
    }

    [Fact]
    public void EachFlavourBringsItsOwnCublas()
    {
        Assert.Contains("cublas64_12.dll", CudaCatalog.Cuda12.AllLibraries);
        Assert.Contains("cublas64_13.dll", CudaCatalog.Cuda13.AllLibraries);
    }

    [Fact]
    public void BothFlavoursBringTheLibrariesLlamaCppNeeds()
    {
        foreach (var flavour in CudaCatalog.All)
        {
            foreach (var required in new[] { "llama.dll", "ggml.dll", "ggml-base.dll", "ggml-cuda.dll" })
            {
                Assert.Contains(required, flavour.AllLibraries);
            }
        }
    }

    [Fact]
    public void NewerCardsPreferTheSmallerBackend()
    {
        // Both would work on an RTX 3060; CUDA 13 is a third of the download.
        Assert.True(CudaCatalog.Cuda13.TotalBytes < CudaCatalog.Cuda12.TotalBytes);
        Assert.Equal("cuda13", CudaCatalog.SelectFor(Card("RTX 3060", 8, 6))?.Id);
    }
}
