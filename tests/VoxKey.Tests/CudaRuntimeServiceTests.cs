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
}
