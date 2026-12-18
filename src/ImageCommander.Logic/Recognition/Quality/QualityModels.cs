using System.Security.Cryptography;
using System.Text;

namespace ImageCommander.Logic.Recognition.Quality;

/// <summary>The models that rate pictures, downloaded once into the app data folder: OpenAI CLIP ViT-B/32 (image part,
/// ONNX export by Xenova, MIT) and the LAION aesthetic predictor for it (MIT). Both URLs are pinned to a commit.</summary>
public static class QualityModels
{
    /// <param name="Sha256">Checksum of the file, or null if only <paramref name="GitBlobSha1"/> is known.</param>
    /// <param name="GitBlobSha1">Git's object id of the file (SHA-1 of "blob {size}\0" + content), as GitHub lists it.</param>
    public sealed record Model(string FileName, string Url, long Size, string? Sha256 = null, string? GitBlobSha1 = null);

    /// <summary>CLIP image encoder: a 224×224 picture in, 512 numbers ("image_embeds") out.</summary>
    public static readonly Model Clip = new(
        "clip-vit-base-patch32-vision.onnx",
        "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/6b7c523703ae26e39be4b03774966f8571c7f523/onnx/vision_model.onnx",
        351_685_709,
        Sha256: "fd6e1402a588279d1723c7534d4bcba5bc0b14b47dfab0e46f8c47b8270d7d40");

    /// <summary>Linear layer 512 → 1 trained on human ratings (SAC, LOGOS, AVA): about 1 (poor) to 10 (beautiful).
    /// A PyTorch file; only its two raw weight arrays are read (no pickle code runs).</summary>
    public static readonly Model AestheticHead = new(
        "laion-aesthetic-vit-b-32-linear.pth",
        "https://raw.githubusercontent.com/LAION-AI/aesthetic-predictor/6d122adad522ab246644d9dc1c6d7a3810ee255f/sa_0_4_vit_b_32_linear.pth",
        3_047,
        GitBlobSha1: "405759ff8e5111e1f23280d4da07be232b25db0d");

    private static readonly Model[] All = [Clip, AestheticHead];

    /// <summary>Stored with every rated picture; a different value means it was rated another way and is rated again.</summary>
    public const string Version = "clip-b32+laion-sa04-linear+lap1024";

    public const string Attribution = "Bewertung: OpenAI CLIP (MIT) und LAION Aesthetic Predictor (MIT)";

    public static long TotalSize => All.Sum(m => m.Size);

    public static bool IsAvailable(string directory) =>
        All.All(m => new FileInfo(PathOf(directory, m)) is { Exists: true } f && f.Length == m.Size);

    public static string PathOf(string directory, Model model) => Path.Combine(directory, model.FileName);

    /// <summary>Downloads the missing models (about 335 MB) and checks their checksums.</summary>
    public static Task DownloadAsync(string directory, Action<string>? status = null, CancellationToken ct = default) =>
        DownloadModelsAsync(directory, All, status, ct);

    /// <summary>Downloads those of <paramref name="models"/> that are missing and checks their checksums.</summary>
    internal static async Task DownloadModelsAsync(string directory, IReadOnlyList<Model> models, Action<string>? status, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ImageCommander/1.0");

        foreach (var model in models)
        {
            var target = PathOf(directory, model);
            if (new FileInfo(target) is { Exists: true } existing && existing.Length == model.Size) continue;

            var tmp = target + ".tmp";
            using (var response = await http.GetAsync(model.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var file = File.Create(tmp);
                var buffer = new byte[81920];
                long done = 0, lastReport = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    if (done - lastReport > 1024 * 1024)
                    {
                        lastReport = done;
                        status?.Invoke($"Lade {model.FileName}… {done * 100 / model.Size} % ({done / 1024 / 1024} von {model.Size / 1024 / 1024} MB)");
                    }
                }
            }

            if (!await MatchesAsync(tmp, model, ct))
            {
                File.Delete(tmp);
                throw new InvalidDataException($"{model.FileName}: Prüfsumme stimmt nicht, Download verworfen.");
            }
            File.Move(tmp, target, overwrite: true);
        }
    }

    internal static async Task<bool> MatchesAsync(string path, Model model, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length != model.Size) return false;
        if (model.Sha256 != null)
        {
            await using var stream = File.OpenRead(path);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct)) == model.Sha256;
        }
        if (model.GitBlobSha1 != null)
            return GitBlobSha1(await File.ReadAllBytesAsync(path, ct)) == model.GitBlobSha1;
        return false;
    }

    /// <summary>Git's object id of a file: SHA-1 over "blob {length}\0" followed by the content.</summary>
    public static string GitBlobSha1(byte[] content)
    {
        using var sha = SHA1.Create();
        var header = Encoding.ASCII.GetBytes($"blob {content.Length}\0");
        sha.TransformBlock(header, 0, header.Length, null, 0);
        sha.TransformFinalBlock(content, 0, content.Length);
        return Convert.ToHexStringLower(sha.Hash!);
    }
}
