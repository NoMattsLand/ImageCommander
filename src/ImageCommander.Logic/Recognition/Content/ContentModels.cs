using ImageCommander.Logic.Recognition.Quality;

namespace ImageCommander.Logic.Recognition.Content;

/// <summary>The text half of OpenAI CLIP ViT-B/32 (8-bit ONNX export by Xenova, MIT) and its tokenizer, from the same
/// pinned commit as the image half used by the rating. With it, a search text becomes 512 numbers that can be compared
/// with the embeddings the rating stored for every picture.</summary>
public static class ContentModels
{
    private const string Base = "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/6b7c523703ae26e39be4b03774966f8571c7f523";

    public static readonly QualityModels.Model TextEncoder = new(
        "clip-vit-base-patch32-text-int8.onnx", Base + "/onnx/text_model_quantized.onnx", 64_504_507,
        Sha256: "73baab855d406190da9faa498cfedf65f15cf309f4cc7385b7b032e6d08e5c3a");

    public static readonly QualityModels.Model Vocab = new(
        "clip-vit-base-patch32-vocab.json", Base + "/vocab.json", 862_328,
        GitBlobSha1: "182766ce89b439768edadda342519f33802f5364");

    public static readonly QualityModels.Model Merges = new(
        "clip-vit-base-patch32-merges.txt", Base + "/merges.txt", 524_619,
        GitBlobSha1: "76e821f1b6f0a9709293c3b6b51ed90980b3166b");

    private static readonly QualityModels.Model[] All = [TextEncoder, Vocab, Merges];

    public static long TotalSize => All.Sum(m => m.Size);

    public static bool IsAvailable(string directory) =>
        All.All(m => new FileInfo(QualityModels.PathOf(directory, m)) is { Exists: true } f && f.Length == m.Size);

    /// <summary>Downloads the missing files (about 63 MB) and checks their checksums.</summary>
    public static Task DownloadAsync(string directory, Action<string>? status = null, CancellationToken ct = default) =>
        QualityModels.DownloadModelsAsync(directory, All, status, ct);
}
