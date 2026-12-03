using System.Net;
using System.Security.Cryptography;
using System.Text;
using VoxKey.Core.Downloads;

namespace VoxKey.Tests;

/// <summary>Serves a fixed byte array, honouring Range requests like Hugging Face does.</summary>
internal sealed class FakeContentHandler(byte[] content) : HttpMessageHandler
{
    public int RequestCount { get; private set; }

    public List<long> ResumeOffsets { get; } = [];

    public bool SupportsRange { get; set; } = true;

    public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

    public byte[] Content { get; set; } = content;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestCount++;

        if (StatusCode != HttpStatusCode.OK)
        {
            return Task.FromResult(new HttpResponseMessage(StatusCode));
        }

        var from = request.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0;
        ResumeOffsets.Add(from);

        if (from > 0 && !SupportsRange)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Content),
            });
        }

        var slice = Content.Skip((int)from).ToArray();
        return Task.FromResult(new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(slice),
        });
    }
}

public sealed class ModelDownloadServiceTests
{
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes(new string('x', 5_000));

    private static string Sha256Of(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static ModelDefinition Model(string? sha = null, long? bytes = null) => new(
        "test-model",
        "Test model",
        [new ModelFile("weights.bin", "https://example.invalid/weights.bin", sha ?? Sha256Of(Payload), bytes ?? Payload.Length)]);

    private static (ModelDownloadService Service, FakeContentHandler Handler) Build(TempDirectory dir, byte[]? content = null)
    {
        var handler = new FakeContentHandler(content ?? Payload);
        return (new ModelDownloadService(dir.Path, new HttpClient(handler)), handler);
    }

    [Fact]
    public async Task AVerifiedFileIsDownloadedAndRenamedIntoPlace()
    {
        using var dir = new TempDirectory();
        var (service, _) = Build(dir);
        var model = Model();

        await service.DownloadAsync(model, cancellationToken: TestContext.Current.CancellationToken);

        var path = Path.Combine(dir.Path, model.FolderName, "weights.bin");
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(path + ".partial"));
        Assert.Equal(Payload.Length, new FileInfo(path).Length);
        Assert.True(service.IsInstalled(model));
    }

    [Fact]
    public async Task TheManifestRecordsTheVerifiedFile()
    {
        using var dir = new TempDirectory();
        var (service, _) = Build(dir);
        var model = Model();

        await service.DownloadAsync(model, cancellationToken: TestContext.Current.CancellationToken);

        var manifest = ModelManifest.Load(service.ManifestPath);
        var entry = manifest.Find(model.Id);
        Assert.NotNull(entry);
        Assert.True(entry!.Files.Single().Verified);
        Assert.Equal(Sha256Of(Payload), entry.Files.Single().Sha256);
    }

    [Fact]
    public async Task AChecksumMismatchDiscardsTheDownload()
    {
        using var dir = new TempDirectory();
        var (service, _) = Build(dir);
        var model = Model(sha: new string('a', 64));

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(
            () => service.DownloadAsync(model, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("checksum", ex.Message);
        Assert.False(File.Exists(Path.Combine(dir.Path, model.FolderName, "weights.bin")));
        Assert.False(File.Exists(Path.Combine(dir.Path, model.FolderName, "weights.bin.partial")));
    }

    [Fact]
    public async Task AnInterruptedDownloadResumesFromWhereItStopped()
    {
        using var dir = new TempDirectory();
        var (service, handler) = Build(dir);
        var model = Model();

        var folder = Path.Combine(dir.Path, model.FolderName);
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(
            Path.Combine(folder, "weights.bin.partial"),
            Payload.Take(2_000).ToArray(),
            TestContext.Current.CancellationToken);

        await service.DownloadAsync(model, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([2_000L], handler.ResumeOffsets);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(
            Path.Combine(folder, "weights.bin"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AServerThatIgnoresRangeStartsOverCleanly()
    {
        using var dir = new TempDirectory();
        var (service, handler) = Build(dir);
        handler.SupportsRange = false;
        var model = Model();

        var folder = Path.Combine(dir.Path, model.FolderName);
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(
            Path.Combine(folder, "weights.bin.partial"),
            Payload.Take(2_000).ToArray(),
            TestContext.Current.CancellationToken);

        await service.DownloadAsync(model, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(Payload, await File.ReadAllBytesAsync(
            Path.Combine(folder, "weights.bin"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnOversizedPartialIsThrownAway()
    {
        using var dir = new TempDirectory();
        var (service, handler) = Build(dir);
        var model = Model();

        var folder = Path.Combine(dir.Path, model.FolderName);
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(
            Path.Combine(folder, "weights.bin.partial"),
            new byte[Payload.Length + 500],
            TestContext.Current.CancellationToken);

        await service.DownloadAsync(model, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([0L], handler.ResumeOffsets);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(
            Path.Combine(folder, "weights.bin"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnHttpErrorIsReportedAsSomethingRetryable()
    {
        using var dir = new TempDirectory();
        var (service, handler) = Build(dir);
        handler.StatusCode = HttpStatusCode.NotFound;

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(
            () => service.DownloadAsync(Model(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("404", ex.Message);
    }

    [Fact]
    public async Task AnUnpinnedModelIsRefusedBeforeAnythingIsFetched()
    {
        using var dir = new TempDirectory();
        var (service, handler) = Build(dir);
        var model = new ModelDefinition("unpinned", "Unpinned",
            [new ModelFile("weights.bin", "https://example.invalid/w.bin", null, 0)]);

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(
            () => service.DownloadAsync(model, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("checksum", ex.Message);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task AnAlreadyInstalledFileIsNotFetchedAgain()
    {
        using var dir = new TempDirectory();
        var (service, handler) = Build(dir);
        var model = Model();

        await service.DownloadAsync(model, cancellationToken: TestContext.Current.CancellationToken);
        var after = handler.RequestCount;

        await service.DownloadAsync(model, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(after, handler.RequestCount);
    }

    [Fact]
    public async Task AFilePresentButNeverVerifiedIsDownloadedAgain()
    {
        using var dir = new TempDirectory();
        var (service, handler) = Build(dir);
        var model = Model();

        var folder = Path.Combine(dir.Path, model.FolderName);
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(
            Path.Combine(folder, "weights.bin"), Payload, TestContext.Current.CancellationToken);

        Assert.False(service.IsInstalled(model));

        await service.DownloadAsync(model, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.RequestCount);
        Assert.True(service.IsInstalled(model));
    }

    [Fact]
    public async Task ProgressIsReportedAndEndsAtOneHundredPercent()
    {
        using var dir = new TempDirectory();
        var (service, _) = Build(dir);
        var reports = new List<DownloadProgress>();

        await service.DownloadAsync(
            Model(),
            new Progress<DownloadProgress>(reports.Add),
            TestContext.Current.CancellationToken);

        // Progress is marshalled, so give the callbacks a moment to land.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (reports.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.NotEmpty(reports);
        Assert.Equal(1.0, reports[^1].Fraction);
    }

    [Fact]
    public void EveryCatalogedModelIsPinned()
    {
        // Guards spec §10 step 4: an unpinned entry would be refused at download time, so a
        // bad edit here should fail the build rather than the first run.
        Assert.True(ModelCatalog.Parakeet.IsPinned);
        Assert.True(ModelCatalog.Llm.IsPinned);

        foreach (var file in ModelCatalog.All.SelectMany(model => model.Files))
        {
            Assert.StartsWith("https://huggingface.co/", file.Url);
            Assert.Equal(64, file.Sha256!.Length);
            Assert.True(file.Bytes > 0);
        }
    }

    [Fact]
    public void ParakeetShipsTheFourFilesSherpaOnnxNeeds()
    {
        var names = ModelCatalog.Parakeet.Files.Select(file => file.Name).ToArray();

        Assert.Contains(ModelCatalog.EncoderFileName, names);
        Assert.Contains(ModelCatalog.DecoderFileName, names);
        Assert.Contains(ModelCatalog.JoinerFileName, names);
        Assert.Contains(ModelCatalog.TokensFileName, names);
    }

    [Fact]
    public void TheFullPrecisionModelIsPinnedToo()
    {
        // It is not in ModelCatalog.All (only cards past the VRAM gate fetch it), so the
        // check above does not cover it - and a bad pin here means a 2.4 GB wasted download.
        Assert.True(ModelCatalog.ParakeetGpu.IsPinned);

        foreach (var file in ModelCatalog.ParakeetGpu.Files)
        {
            Assert.True(file.Bytes > 0, $"{file.Name} has no size");
            Assert.Equal(64, file.Sha256!.Length);
            Assert.StartsWith("https://", file.Url);
        }
    }

    [Fact]
    public void TheFullPrecisionModelCarriesItsExternalWeights()
    {
        // encoder.onnx is only the graph; ONNX Runtime resolves encoder.weights beside it.
        // Omitting the weights file would download a model that loads and then fails.
        var names = ModelCatalog.ParakeetGpu.Files.Select(file => file.Name).ToArray();

        Assert.Contains("encoder.onnx", names);
        Assert.Contains("encoder.weights", names);
        Assert.Contains(ModelCatalog.TokensFileName, names);
        Assert.True(ModelCatalog.ParakeetGpu.TotalBytes > 2L * 1024 * 1024 * 1024);
    }

    [Fact]
    public void TheFullPrecisionModelLivesInItsOwnFolder()
    {
        // Both exports put an encoder next to a tokens.txt; sharing a folder would leave
        // ParakeetService picking whichever it found first.
        Assert.NotEqual(ModelCatalog.Parakeet.FolderName, ModelCatalog.ParakeetGpu.FolderName);
    }

    [Fact]
    public void TheInt8ModelIsAlwaysFetchedAsTheFallback()
    {
        // The GPU path can fail at load time on a machine that cleared every check, and the
        // CPU model is what it falls back to - so it has to be on disk regardless.
        Assert.Contains(ModelCatalog.Parakeet, ModelCatalog.All);
        Assert.DoesNotContain(ModelCatalog.ParakeetGpu, ModelCatalog.All);
    }
}
