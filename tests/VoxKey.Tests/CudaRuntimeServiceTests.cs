using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using VoxKey.Core.Downloads;

namespace VoxKey.Tests;

public sealed class CudaRuntimeServiceTests
{
    /// <summary>A stand-in for NVIDIA's package: a zip holding the two libraries, nested as theirs are.</summary>
    private static byte[] BuildPackage(params string[] names)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in names)
            {
                var entry = zip.CreateEntry($"nvidia/cu13/bin/x86_64/{name}");
                using var stream = entry.Open();
                stream.Write(new byte[2048]);
            }
        }

        return memory.ToArray();
    }

    private static (CudaRuntimeService Service, FakeContentHandler Handler) Build(TempDirectory dir, byte[] package)
    {
        var handler = new FakeContentHandler(package);
        return (new CudaRuntimeService(dir.Path, new HttpClient(handler)), handler);
    }

    /// <summary>The real service pins NVIDIA's size and hash; tests need the fake package's.</summary>
    private static async Task InstallWithPinnedPackageAsync(CudaRuntimeService service, byte[] package)
    {
        // The service verifies against its compiled-in constants, so a fake package only
        // reaches extraction if those match. Assert the guard instead of defeating it.
        var ex = await Assert.ThrowsAsync<ModelDownloadException>(
            () => service.InstallAsync(cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("bytes", ex.Message);
        await Task.CompletedTask;
    }

    [Fact]
    public void TheDownloadIsPinnedToNvidiasOwnPackage()
    {
        Assert.StartsWith("https://files.pythonhosted.org/", CudaRuntimeService.PackageUrl);
        Assert.Equal(64, CudaRuntimeService.PackageSha256.Length);
        Assert.True(CudaRuntimeService.PackageBytes > 0);
    }

    [Fact]
    public void BothLibrariesLlamaCppImportsAreRequired()
    {
        Assert.Contains("cublas64_13.dll", CudaRuntimeService.RequiredLibraries);
        Assert.Contains("cublasLt64_13.dll", CudaRuntimeService.RequiredLibraries);
    }

    [Fact]
    public void AnEmptyFolderIsNotInstalled()
    {
        using var dir = new TempDirectory();

        Assert.False(new CudaRuntimeService(dir.Path).IsInstalled);
    }

    [Fact]
    public void BothLibrariesPresentCountsAsInstalled()
    {
        using var dir = new TempDirectory();
        foreach (var name in CudaRuntimeService.RequiredLibraries)
        {
            File.WriteAllBytes(dir.File(name), new byte[16]);
        }

        Assert.True(new CudaRuntimeService(dir.Path).IsInstalled);
    }

    [Fact]
    public void OneLibraryMissingIsNotInstalled()
    {
        using var dir = new TempDirectory();
        File.WriteAllBytes(dir.File(CudaRuntimeService.RequiredLibraries[0]), new byte[16]);

        Assert.False(new CudaRuntimeService(dir.Path).IsInstalled);
    }

    [Fact]
    public void AnEmptyLibraryFileIsNotInstalled()
    {
        using var dir = new TempDirectory();
        foreach (var name in CudaRuntimeService.RequiredLibraries)
        {
            File.WriteAllBytes(dir.File(name), []);
        }

        Assert.False(new CudaRuntimeService(dir.Path).IsInstalled);
    }

    [Fact]
    public async Task AnAlreadyInstalledRuntimeIsNotDownloadedAgain()
    {
        using var dir = new TempDirectory();
        foreach (var name in CudaRuntimeService.RequiredLibraries)
        {
            File.WriteAllBytes(dir.File(name), new byte[16]);
        }

        var (service, handler) = Build(dir, BuildPackage(CudaRuntimeService.RequiredLibraries));

        await service.InstallAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task APackageOfTheWrongSizeIsRefusedBeforeExtraction()
    {
        // Guards the pinning: a package that is not NVIDIA's exact file never gets unpacked.
        using var dir = new TempDirectory();
        var (service, _) = Build(dir, BuildPackage(CudaRuntimeService.RequiredLibraries));

        await InstallWithPinnedPackageAsync(service, []);

        Assert.False(service.IsInstalled);
        Assert.Empty(Directory.GetFiles(dir.Path, "*.dll"));
    }

    [Fact]
    public async Task AFailedInstallLeavesNoUnpackedArchiveBehind()
    {
        using var dir = new TempDirectory();
        var (service, _) = Build(dir, BuildPackage(CudaRuntimeService.RequiredLibraries));

        await InstallWithPinnedPackageAsync(service, []);

        // The .partial is kept on purpose, so an interrupted download resumes rather than
        // starting the 404 MB fetch again; only a checksum mismatch discards it.
        Assert.Empty(Directory.GetFiles(dir.Path, "*.zip"));
        Assert.Single(Directory.GetFiles(dir.Path, "*.partial"));
    }
}
