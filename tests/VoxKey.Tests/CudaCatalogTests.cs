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

    // ---------------- GPU speech-to-text ----------------

    [Theory]
    // The gate is 10 GB: enough for the fp32 speech model (3,375 MiB) and the cleanup model
    // (2,701 MiB) with real room left, because running them with 15 MiB spare was measured
    // to collapse cleanup from 500 ms to ~4,900 ms (docs/MODELS.md).
    [InlineData(6_144, false)]  // RTX 3060 Laptop - this project's card
    [InlineData(8_192, false)]  // fits on paper, too little headroom to risk
    [InlineData(10_239, false)] // just under
    [InlineData(10_240, true)]  // exactly the threshold
    [InlineData(11_264, true)]  // GTX 1080 Ti
    [InlineData(24_576, true)]  // RTX 4090
    public void SpeechGoesOnTheGpuOnlyWithRealVramHeadroom(long vramMiB, bool expected)
    {
        Assert.Equal(expected, CudaCatalog.SupportsGpuSpeech(Card("card", 8, 6, vramMiB)));
    }

    [Fact]
    public void APascalCardWithRoomStillGetsGpuSpeech()
    {
        // The 1080 Ti is the case this was built for: 11 GB, but CUDA 12 only.
        var card = Card("GeForce GTX 1080 Ti", 6, 1, 11_264);

        Assert.True(CudaCatalog.SupportsGpuSpeech(card));
        Assert.Equal("cuda12", CudaCatalog.SelectFor(card)!.Id);
    }

    [Fact]
    public void ACardWithNoBackendNeverGetsGpuSpeech()
    {
        // All the VRAM in the world is no use without a CUDA build for the architecture.
        Assert.False(CudaCatalog.SupportsGpuSpeech(Card("GeForce GTX 780", 3, 5, 24_576)));
        Assert.False(CudaCatalog.SupportsGpuSpeech(null));
    }

    [Fact]
    public void EverySpeechPackageIsPinned()
    {
        // AllPackages deliberately excludes the speech runtime, so the pinning check above
        // does not cover these.
        foreach (var flavour in CudaCatalog.All)
        {
            Assert.NotEmpty(flavour.SpeechRuntime);

            foreach (var package in flavour.SpeechRuntime)
            {
                Assert.True(package.Bytes > 0, $"{flavour.Id}/{package.DisplayName} has no size");
                Assert.Equal(64, package.Sha256.Length);
                Assert.StartsWith("https://", package.Url);
                Assert.NotEmpty(package.Libraries);
            }

            Assert.Equal(flavour.SpeechRuntime.Sum(p => p.Bytes), flavour.SpeechBytes);
        }
    }

    [Fact]
    public void TheSpeechRuntimeBringsSherpaAndCudnn()
    {
        foreach (var flavour in CudaCatalog.All)
        {
            // ONNX Runtime loads cuDNN by plain name for the fp32 encoder's convolutions.
            Assert.Contains(flavour.SpeechLibraries, name => name.StartsWith("cudnn64_"));
            Assert.Contains("onnxruntime_providers_cuda.dll", flavour.SpeechLibraries);
            Assert.Contains("sherpa-onnx-c-api.dll", flavour.SpeechLibraries);
        }
    }

    [Fact]
    public void TheSpeechRuntimeIsSeparateFromTheCleanupBackend()
    {
        // Two independent downloads: a card can have cleanup on the GPU and speech on the
        // CPU, which is what every card under the VRAM gate does.
        foreach (var flavour in CudaCatalog.All)
        {
            Assert.DoesNotContain("llama.dll", flavour.SpeechLibraries);
            Assert.DoesNotContain(flavour.AllLibraries, name => name.StartsWith("sherpa-onnx"));

            // The cleanup backend's advertised size must not include the speech download,
            // or the first-run dialog would quote a figure twice the real one.
            Assert.Equal(flavour.AllPackages.Sum(p => p.Bytes), flavour.TotalBytes);
            Assert.DoesNotContain(flavour.SpeechRuntime, package => flavour.AllPackages.Contains(package));
        }
    }

    [Theory]
    [InlineData(6_144)]  // RTX 3060 Laptop
    [InlineData(8_192)]  // the case the override exists for
    public void TheVramGateCanBeOverridden(long vramMiB)
    {
        var card = Card("card", 8, 6, vramMiB);

        Assert.False(CudaCatalog.ShouldUseGpuSpeech(card, preference: null));
        Assert.True(CudaCatalog.ShouldUseGpuSpeech(card, preference: true));
    }

    [Fact]
    public void OverridingTheGateChangesNothingForACardAlreadyPastIt()
    {
        var card = Card("RTX 4090", 8, 9, 24_576);

        Assert.True(CudaCatalog.ShouldUseGpuSpeech(card, preference: null));
        Assert.True(CudaCatalog.ShouldUseGpuSpeech(card, preference: true));
    }

    [Fact]
    public void ACardWithRoomCanStillBeToldNo()
    {
        // The VRAM may be wanted for a game. An explicit "off" has to beat the gate, or the
        // checkbox would silently re-tick itself on the next launch.
        var card = Card("RTX 4090", 8, 9, 24_576);

        Assert.True(CudaCatalog.SupportsGpuSpeech(card));
        Assert.False(CudaCatalog.ShouldUseGpuSpeech(card, preference: false));
    }

    [Fact]
    public void NoPreferenceEverOverridesAMissingRuntime()
    {
        var kepler = Card("GTX 780", 3, 5, 24_576);

        Assert.False(CudaCatalog.ShouldUseGpuSpeech(kepler, preference: true));
        Assert.False(CudaCatalog.ShouldUseGpuSpeech(kepler, preference: false));
        Assert.False(CudaCatalog.ShouldUseGpuSpeech(kepler, preference: null));
    }

    [Theory]
    [InlineData(3, 5)]  // Kepler - no CUDA backend at all
    [InlineData(0, 0)]  // unknown architecture
    public void TheOverrideCannotConjureARuntimeThatDoesNotExist(int major, int minor)
    {
        // The VRAM gate is a judgement call; having a build for the architecture is not.
        var card = Card("card", major, minor, 24_576);

        Assert.False(CudaCatalog.CanRunGpuSpeech(card));
        Assert.False(CudaCatalog.ShouldUseGpuSpeech(card, preference: true));
        Assert.False(CudaCatalog.ShouldUseGpuSpeech(null, preference: true));
    }

    [Fact]
    public void CapabilityAndHeadroomAreSeparateQuestions()
    {
        var small = Card("RTX 3060", 8, 6, 6_144);

        // Can run it, judged not to - which is exactly what the override addresses.
        Assert.True(CudaCatalog.CanRunGpuSpeech(small));
        Assert.False(CudaCatalog.SupportsGpuSpeech(small));
    }

    [Fact]
    public void TheGpuSpeechDownloadIsNotOneFigureForBothBackends()
    {
        // Quoting a single "about 3.6 GB" in the UI was wrong for CUDA 13 by 400 MB. The
        // two differ because CUDA 12's sherpa build and cuDNN are both larger.
        var thirteen = ModelCatalog.ParakeetGpu.TotalBytes + CudaCatalog.Cuda13.SpeechBytes;
        var twelve = ModelCatalog.ParakeetGpu.TotalBytes + CudaCatalog.Cuda12.SpeechBytes;

        Assert.True(twelve > thirteen, "CUDA 12's speech runtime should be the larger download");
        Assert.True(twelve - thirteen > 256L * 1024 * 1024,
            "the gap is big enough that one quoted figure cannot stand for both");

        // Sanity-check the magnitudes the docs and the Settings text quote.
        Assert.InRange(thirteen / (1024.0 * 1024 * 1024), 3.0, 3.4);
        Assert.InRange(twelve / (1024.0 * 1024 * 1024), 3.4, 3.9);
    }

    // ---------------- How promising it looks per card ----------------

    [Theory]
    // A 6 GB card: measured at 4.9 s cleanup. Telling this one "a cautious margin" was wrong.
    [InlineData(6_144, GpuSpeechOutlook.Discouraged)]
    [InlineData(7_168, GpuSpeechOutlook.Uncertain)]
    // An 8 GB card - the case this split exists for. More room than anything measured working.
    [InlineData(8_192, GpuSpeechOutlook.Promising)]
    [InlineData(10_240, GpuSpeechOutlook.Automatic)]
    [InlineData(24_576, GpuSpeechOutlook.Automatic)]
    public void EachCardSizeGetsItsOwnAnswer(long vramMiB, GpuSpeechOutlook expected)
    {
        Assert.Equal(expected, CudaCatalog.OutlookFor(Card("card", 8, 6, vramMiB), includeCleanup: true));
    }

    [Fact]
    public void AnArchitectureWithNoRuntimeIsNeverPromising()
    {
        // However much VRAM it has - the outlook must not talk a Kepler owner into a setting
        // that cannot do anything for them.
        Assert.Equal(GpuSpeechOutlook.NotPossible,
            CudaCatalog.OutlookFor(Card("GTX 780", 3, 5, 24_576), includeCleanup: true));
        Assert.Equal(GpuSpeechOutlook.NotPossible,
            CudaCatalog.OutlookFor(null, includeCleanup: true));
    }

    [Fact]
    public void TurningAiCleanupOffFreesTheRoomItWouldHaveTaken()
    {
        // With no cleanup model resident there is nothing for speech to contend with, so the
        // same 6 GB card goes from "don't" to "fine".
        var card = Card("RTX 3060", 8, 6, 6_144);

        Assert.Equal(GpuSpeechOutlook.Discouraged, CudaCatalog.OutlookFor(card, includeCleanup: true));
        Assert.Equal(GpuSpeechOutlook.Promising, CudaCatalog.OutlookFor(card, includeCleanup: false));
    }

    [Fact]
    public void TheProjectionIsTheMeasuredFootprintsSubtracted()
    {
        var card = Card("card", 8, 6, 8_192);

        Assert.Equal(
            8_192 - CudaCatalog.Fp32SpeechVramMiB - CudaCatalog.CleanupVramMiB,
            CudaCatalog.ProjectedHeadroomMiB(card, includeCleanup: true));

        // The 6 GB card this was built on: 68 MiB, which matches the 15 MiB actually
        // measured closely enough to trust the arithmetic on other cards.
        Assert.InRange(
            CudaCatalog.ProjectedHeadroomMiB(Card("card", 8, 6, 6_144), includeCleanup: true),
            0, 200);
    }

    [Fact]
    public void ACardUnderTheGateIsStillNotSwitchedOnByItself()
    {
        // "Promising" is advice, not a decision - an 8 GB card must still wait to be asked.
        var card = Card("RTX 3070", 8, 6, 8_192);

        Assert.Equal(GpuSpeechOutlook.Promising, CudaCatalog.OutlookFor(card, includeCleanup: true));
        Assert.False(CudaCatalog.SupportsGpuSpeech(card));
        Assert.False(CudaCatalog.ShouldUseGpuSpeech(card, preference: null));
        Assert.True(CudaCatalog.ShouldUseGpuSpeech(card, preference: true));
    }
}
