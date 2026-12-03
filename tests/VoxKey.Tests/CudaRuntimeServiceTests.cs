using VoxKey.Core.Downloads;

namespace VoxKey.Tests;

public sealed class CudaRuntimeServiceTests
{
    private static CudaFlavour Flavour => CudaCatalog.Cuda13;

    private static void PlaceLibraries(string directory, IEnumerable<string> names)
    {
        Directory.CreateDirectory(directory);
        foreach (var name in names)
        {
            File.WriteAllBytes(Path.Combine(directory, name), new byte[16]);
        }
    }

    [Fact]
    public void AnEmptyFolderIsNotInstalled()
    {
        using var dir = new TempDirectory();

        Assert.False(new CudaRuntimeService(dir.Path).IsInstalled(Flavour));
    }

    [Fact]
    public void EveryLibraryPresentCountsAsInstalled()
    {
        using var dir = new TempDirectory();
        var service = new CudaRuntimeService(dir.Path);

        PlaceLibraries(
            service.DirectoryFor(Flavour),
            Flavour.AllLibraries.Append(CudaRuntimeService.SharedCpuLibrary));

        Assert.True(service.IsInstalled(Flavour));
    }

    [Fact]
    public void TheSharedCpuLibraryIsRequiredToo()
    {
        // ggml.dll imports ggml-cpu.dll, which neither CUDA package ships. Forgetting it is
        // exactly the bug that made the first installer ship a backend that could not load.
        using var dir = new TempDirectory();
        var service = new CudaRuntimeService(dir.Path);

        PlaceLibraries(service.DirectoryFor(Flavour), Flavour.AllLibraries);

        Assert.False(service.IsInstalled(Flavour));
    }

    [Fact]
    public void OneMissingLibraryIsNotInstalled()
    {
        using var dir = new TempDirectory();
        var service = new CudaRuntimeService(dir.Path);
        var all = Flavour.AllLibraries.Append(CudaRuntimeService.SharedCpuLibrary).ToArray();

        PlaceLibraries(service.DirectoryFor(Flavour), all[..^1]);

        Assert.False(service.IsInstalled(Flavour));
    }

    [Fact]
    public void AnEmptyFileDoesNotCount()
    {
        using var dir = new TempDirectory();
        var service = new CudaRuntimeService(dir.Path);
        var directory = service.DirectoryFor(Flavour);

        PlaceLibraries(directory, Flavour.AllLibraries.Append(CudaRuntimeService.SharedCpuLibrary));
        File.WriteAllBytes(Path.Combine(directory, Flavour.AllLibraries[0]), []);

        Assert.False(service.IsInstalled(Flavour));
    }

    [Fact]
    public void EachFlavourInstallsIntoItsOwnFolder()
    {
        using var dir = new TempDirectory();
        var service = new CudaRuntimeService(dir.Path);

        var twelve = service.DirectoryFor(CudaCatalog.Cuda12);
        var thirteen = service.DirectoryFor(CudaCatalog.Cuda13);

        Assert.NotEqual(twelve, thirteen);
        Assert.EndsWith("cuda12", twelve);
        Assert.EndsWith("cuda13", thirteen);
    }

    [Fact]
    public void InstallingOneFlavourDoesNotSatisfyTheOther()
    {
        using var dir = new TempDirectory();
        var service = new CudaRuntimeService(dir.Path);

        PlaceLibraries(
            service.DirectoryFor(CudaCatalog.Cuda13),
            CudaCatalog.Cuda13.AllLibraries.Append(CudaRuntimeService.SharedCpuLibrary));

        Assert.True(service.IsInstalled(CudaCatalog.Cuda13));
        Assert.False(service.IsInstalled(CudaCatalog.Cuda12));
    }

    // ---------------- GPU speech-to-text ----------------

    [Fact]
    public void TheSpeechRuntimeInstallsBesideTheCleanupBackend()
    {
        using var dir = new TempDirectory();
        var service = new CudaRuntimeService(dir.Path);

        var cleanup = service.DirectoryFor(Flavour);
        var speech = service.SpeechDirectoryFor(Flavour);

        Assert.NotEqual(cleanup, speech);
        Assert.EndsWith("cuda13-speech", speech);
    }

    [Fact]
    public void EverySpeechLibraryPresentCountsAsInstalled()
    {
        using var dir = new TempDirectory();
        var service = new CudaRuntimeService(dir.Path);

        PlaceLibraries(service.SpeechDirectoryFor(Flavour), Flavour.SpeechLibraries);

        Assert.True(service.IsSpeechInstalled(Flavour));
    }

    [Fact]
    public void OneMissingSpeechLibraryIsNotInstalled()
    {
        // A partial cuDNN is the likely failure: ONNX Runtime loads its pieces by plain name
        // at the first convolution, long after the recogniser reported itself ready.
        using var dir = new TempDirectory();
        var service = new CudaRuntimeService(dir.Path);
        var all = Flavour.SpeechLibraries.ToArray();

        PlaceLibraries(service.SpeechDirectoryFor(Flavour), all[..^1]);

        Assert.False(service.IsSpeechInstalled(Flavour));
    }

    [Fact]
    public void AnEmptySpeechFolderIsNotInstalled()
    {
        using var dir = new TempDirectory();

        Assert.False(new CudaRuntimeService(dir.Path).IsSpeechInstalled(Flavour));
    }

    [Fact]
    public void TheCleanupBackendDoesNotSatisfyTheSpeechRuntime()
    {
        // Two separate downloads - having one must never be read as having the other.
        using var dir = new TempDirectory();
        var service = new CudaRuntimeService(dir.Path);

        PlaceLibraries(
            service.DirectoryFor(Flavour),
            Flavour.AllLibraries.Append(CudaRuntimeService.SharedCpuLibrary));

        Assert.True(service.IsInstalled(Flavour));
        Assert.False(service.IsSpeechInstalled(Flavour));
    }

    [Fact]
    public void TheSpeechRuntimeDoesNotSatisfyTheCleanupBackend()
    {
        using var dir = new TempDirectory();
        var service = new CudaRuntimeService(dir.Path);

        PlaceLibraries(service.SpeechDirectoryFor(Flavour), Flavour.SpeechLibraries);

        Assert.True(service.IsSpeechInstalled(Flavour));
        Assert.False(service.IsInstalled(Flavour));
    }

    [Fact]
    public void EachFlavourKeepsItsOwnSpeechFolder()
    {
        using var dir = new TempDirectory();
        var service = new CudaRuntimeService(dir.Path);

        PlaceLibraries(
            service.SpeechDirectoryFor(CudaCatalog.Cuda12),
            CudaCatalog.Cuda12.SpeechLibraries);

        Assert.True(service.IsSpeechInstalled(CudaCatalog.Cuda12));
        Assert.False(service.IsSpeechInstalled(CudaCatalog.Cuda13));
    }

    [Fact]
    public void AnEmptySpeechFileDoesNotCount()
    {
        using var dir = new TempDirectory();
        var service = new CudaRuntimeService(dir.Path);
        var directory = service.SpeechDirectoryFor(Flavour);

        PlaceLibraries(directory, Flavour.SpeechLibraries);
        File.WriteAllBytes(Path.Combine(directory, Flavour.SpeechLibraries[0]), []);

        Assert.False(service.IsSpeechInstalled(Flavour));
    }
}
