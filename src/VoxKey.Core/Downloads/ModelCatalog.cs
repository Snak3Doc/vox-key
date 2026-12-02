namespace VoxKey.Core.Downloads;

/// <summary>One file that makes up a model, pinned by URL, size and SHA-256.</summary>
public sealed record ModelFile(string Name, string Url, string? Sha256, long Bytes)
{
    /// <summary>
    /// False until the real checksum has been recorded. The downloader refuses unpinned files,
    /// so an unverified model can never reach a user's machine.
    /// </summary>
    public bool IsPinned => Sha256 is { Length: 64 } && Bytes > 0;
}

public sealed record ModelDefinition(
    string Id,
    string DisplayName,
    IReadOnlyList<ModelFile> Files)
{
    /// <summary>Folder name under %LocalAppData%\VoxKey\models.</summary>
    public string FolderName => Id;

    public long TotalBytes => Files.Sum(file => file.Bytes);

    public bool IsPinned => Files.Count > 0 && Files.All(file => file.IsPinned);
}

/// <summary>
/// What VoxKey downloads on first run (spec §5.2, §7). These values are compiled in and are
/// the only thing trusted; <c>manifest.json</c> on disk merely records what has been verified
/// locally, so tampering with it cannot make the app accept a different file.
///
/// Every URL, size and SHA-256 below was read back from each file's Git LFS pointer on
/// Hugging Face, which is the authoritative hash — not from an ETag header, which a CDN may
/// rewrite. To re-pin after a model is updated, run:
///
///   dotnet run --project tools/VoxKey.Spike -- catalog &lt;url&gt; [url...]
///
/// which prints each line in exactly the shape used here.
/// </summary>
public static class ModelCatalog
{
    private const string ParakeetRepo =
        "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8/resolve/main";

    private const string LlmRepo =
        "https://huggingface.co/unsloth/Qwen3.5-4B-GGUF/resolve/main";

    public const string EncoderFileName = "encoder.int8.onnx";
    public const string DecoderFileName = "decoder.int8.onnx";
    public const string JoinerFileName = "joiner.int8.onnx";
    public const string TokensFileName = "tokens.txt";
    public const string LlmFileName = "Qwen3.5-4B-Q4_K_M.gguf";

    /// <summary>The ONNX model type sherpa-onnx needs for a NeMo transducer export.</summary>
    public const string ParakeetModelType = "nemo_transducer";

    /// <summary>
    /// sherpa-onnx's own export of NVIDIA Parakeet TDT 0.6B v2, published by the sherpa-onnx
    /// maintainer. The int8 build is the one pinned here: it is ~660 MB against several
    /// gigabytes for fp32, which matters on the 6 GB cards this app targets, where Qwen wants
    /// most of the VRAM. (The non-int8 repo also splits its weights into external data files,
    /// so it is not a drop-in swap.)
    /// </summary>
    public static ModelDefinition Parakeet { get; } = new(
        "parakeet-tdt-0.6b-v2",
        "Parakeet TDT 0.6B v2 (speech-to-text)",
        [
            new ModelFile(EncoderFileName, $"{ParakeetRepo}/{EncoderFileName}",
                "92a10bd9c23936ea0566c29f963bc57c2a5df4261b6a8921c39abea66557ca8b", 652_282_309),
            new ModelFile(DecoderFileName, $"{ParakeetRepo}/{DecoderFileName}",
                "4d097bae3bac5c96018d5293ba39f1b657296102b142affda40378f38b020f41", 7_257_753),
            new ModelFile(JoinerFileName, $"{ParakeetRepo}/{JoinerFileName}",
                "77a29f3e5ac7d37074e0af465391b80f314015d5b97f0f90c6c7767f1d56f428", 1_739_080),
            new ModelFile(TokensFileName, $"{ParakeetRepo}/{TokensFileName}",
                "ec182b70dd42113aff6c5372c75cac58c952443eb22322f57bbd7f53977d497d", 9_384),
        ]);

    /// <summary>
    /// Qwen3.5 4B at Q4_K_M, used for the "Light" cleanup pass. Unsloth's GGUF conversion is
    /// pinned because its size (2.74 GB) matches what the spec budgeted and the file is
    /// checksum-verified on download.
    /// </summary>
    public static ModelDefinition Llm { get; } = new(
        "qwen3.5-4b-instruct-q4_k_m",
        "Qwen3.5 4B Instruct (AI cleanup)",
        [
            new ModelFile(LlmFileName, $"{LlmRepo}/{LlmFileName}",
                "00fe7986ff5f6b463e62455821146049db6f9313603938a70800d1fb69ef11a4", 2_740_937_888),
        ]);

    public static IReadOnlyList<ModelDefinition> All { get; } = [Parakeet, Llm];

    public static ModelDefinition? ById(string id) =>
        All.FirstOrDefault(model => string.Equals(model.Id, id, StringComparison.OrdinalIgnoreCase));
}
