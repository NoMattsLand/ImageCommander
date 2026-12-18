using System.IO.Compression;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using ImageCommander.Logic.Recognition.Faces;
using ImageCommander.Logic.Recognition.Similar;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ImageCommander.Logic.Recognition.Quality;

/// <param name="Aesthetic">How beautiful people find the picture, about 1 to 10 (most photos land between 4 and 6).</param>
/// <param name="Sharpness">Detail in the sharpest parts of the picture; below <see cref="PictureQuality.BlurThreshold"/> it is blurry.</param>
/// <param name="Embedding">CLIP embedding (512 numbers, length 1): pictures of similar content point in similar directions.</param>
/// <param name="Hash">Difference hash (<see cref="PerceptualHash"/>): nearly equal for the same picture, rescaled or recompressed.</param>
public sealed record QualityResult(float Aesthetic, float Sharpness, float[]? Embedding = null, ulong? Hash = null);

public interface IQualityAnalyzer
{
    /// <summary>Rates an encoded picture (file content). Throws if the picture cannot be decoded.</summary>
    QualityResult Analyze(byte[] fileContent);
}

/// <summary>Rates one picture: aesthetic score from CLIP + LAION, sharpness from the picture itself. Also keeps what
/// "Ähnliche Bilder" compares: the CLIP embedding and a difference hash. Thread-safe.</summary>
public sealed class PictureQuality : IQualityAnalyzer, IDisposable
{
    /// <summary>Pictures are decoded at most this large; sharpness is measured at this size.</summary>
    public const int DecodeSize = 1024;

    /// <summary>Sharpness below this counts as blurry (shaken or out of focus) and is never a "good" picture.</summary>
    public const float BlurThreshold = 100f; // about the softest 2–3 % of typical phone pictures

    private readonly AestheticScorer _scorer;

    public PictureQuality(AestheticScorer scorer) => _scorer = scorer;

    public static PictureQuality Load(string modelDirectory) => new(new AestheticScorer(
        QualityModels.PathOf(modelDirectory, QualityModels.Clip),
        QualityModels.PathOf(modelDirectory, QualityModels.AestheticHead)));

    public QualityResult Analyze(byte[] fileContent) => Analyze(BgrImage.Decode(fileContent, DecodeSize));

    public QualityResult Analyze(BgrImage image)
    {
        var embedding = _scorer.Embed(image);
        return new(_scorer.Score(embedding), Sharpness.Measure(image), embedding, PerceptualHash.Compute(image));
    }

    public void Dispose() => _scorer.Dispose();
}

/// <summary>Sharpness: variance of the Laplacian (how strongly neighbouring pixels differ) in a 4×4 grid of tiles.
/// The second-sharpest tile counts, so a sharp subject in front of a blurred background still is sharp,
/// while a single noisy or textured spot does not make a shaken picture sharp.</summary>
public static class Sharpness
{
    private const int Grid = 4;

    public static float Measure(BgrImage image)
    {
        int w = image.Width, h = image.Height;
        if (w < 3 || h < 3) return 0;
        var gray = new float[w * h];
        var px = image.Pixels;
        for (int i = 0; i < gray.Length; i++)
            gray[i] = 0.114f * px[i * 3] + 0.587f * px[i * 3 + 1] + 0.299f * px[i * 3 + 2];

        var sum = new double[Grid * Grid];
        var sumSq = new double[Grid * Grid];
        var count = new int[Grid * Grid];
        for (int y = 1; y < h - 1; y++)
        {
            int ty = Math.Min(Grid - 1, y * Grid / h), row = y * w;
            for (int x = 1; x < w - 1; x++)
            {
                int i = row + x;
                float lap = gray[i - 1] + gray[i + 1] + gray[i - w] + gray[i + w] - 4 * gray[i];
                int t = ty * Grid + Math.Min(Grid - 1, x * Grid / w);
                sum[t] += lap;
                sumSq[t] += lap * lap;
                count[t]++;
            }
        }

        var variances = new List<double>(Grid * Grid);
        for (int t = 0; t < Grid * Grid; t++)
        {
            if (count[t] == 0) continue;
            double mean = sum[t] / count[t];
            variances.Add(sumSq[t] / count[t] - mean * mean);
        }
        if (variances.Count == 0) return 0;
        variances.Sort();
        return (float)variances[Math.Max(0, variances.Count - 2)];
    }
}

/// <summary>CLIP ViT-B/32 turns the picture into 512 numbers; the LAION linear layer turns those into a score
/// of about 1–10. Thread-safe (one ONNX session, used by several pictures at once).</summary>
public sealed class AestheticScorer : IDisposable
{
    public const int InputSize = 224;
    public const int Dimensions = 512;

    // CLIP's normalisation (RGB)
    private static readonly float[] Mean = [0.48145466f, 0.4578275f, 0.40821073f];
    private static readonly float[] Std = [0.26862954f, 0.26130258f, 0.27577711f];

    private readonly InferenceSession _session;
    private readonly string _input;
    private readonly float[] _weights;
    private readonly float _bias;

    public AestheticScorer(string clipPath, string headPath)
    {
        using (var head = File.OpenRead(headPath))
            (_weights, _bias) = ReadLinearHead(head);
        _session = new InferenceSession(clipPath, OnnxOptions.Create());
        _input = _session.InputMetadata.Keys.First();
    }

    public float Score(BgrImage image) => Score(Embed(image));

    /// <summary>Score of an embedding from <see cref="Embed"/>.</summary>
    public float Score(ReadOnlySpan<float> embedding) => TensorPrimitives.Dot(embedding, _weights) + _bias;

    /// <summary>The picture's CLIP embedding, length 1.</summary>
    public float[] Embed(BgrImage image)
    {
        using var results = _session.Run([NamedOnnxValue.CreateFromTensor(_input, Preprocess(image))]);
        var output = (results.FirstOrDefault(r => r.Name == "image_embeds") ?? results[0]).AsTensor<float>().ToArray();
        if (output.Length != Dimensions) throw new InvalidDataException($"CLIP lieferte {output.Length} statt {Dimensions} Werte.");
        FaceEmbedder.Normalize(output);
        return output;
    }

    /// <summary>Like CLIP's own preprocessing: shortest side to 224, centre crop 224×224, RGB normalised.</summary>
    public static DenseTensor<float> Preprocess(BgrImage image)
    {
        double scale = (double)InputSize / Math.Min(image.Width, image.Height);
        int w = Math.Max(InputSize, (int)Math.Round(image.Width * scale));
        int h = Math.Max(InputSize, (int)Math.Round(image.Height * scale));
        var resized = image.Resized(w, h);
        int ox = (w - InputSize) / 2, oy = (h - InputSize) / 2;

        const int plane = InputSize * InputSize;
        var tensor = new DenseTensor<float>([1, 3, InputSize, InputSize]);
        var buffer = tensor.Buffer.Span;
        for (int y = 0; y < InputSize; y++)
        {
            for (int x = 0; x < InputSize; x++)
            {
                int s = ((y + oy) * w + x + ox) * 3, d = y * InputSize + x;
                buffer[d] = (resized.Pixels[s + 2] / 255f - Mean[0]) / Std[0];
                buffer[plane + d] = (resized.Pixels[s + 1] / 255f - Mean[1]) / Std[1];
                buffer[2 * plane + d] = (resized.Pixels[s] / 255f - Mean[2]) / Std[2];
            }
        }
        return tensor;
    }

    /// <summary>Reads weight (512 floats) and bias (1 float) of a PyTorch Linear(512, 1) file. The file is a zip
    /// archive whose raw tensors are stored as separate entries ("…/data/0", "…/data/1"); they are told apart by size,
    /// so the pickled index in it is never run.</summary>
    public static (float[] Weights, float Bias) ReadLinearHead(Stream pth)
    {
        using var zip = new ZipArchive(pth, ZipArchiveMode.Read);
        float[]? weights = null;
        float? bias = null;
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.Contains("/data/") || entry.FullName.EndsWith(".pkl", StringComparison.Ordinal)) continue;
            if (entry.Length != Dimensions * 4 && entry.Length != 4) continue;
            using var s = entry.Open();
            var bytes = new byte[entry.Length];
            s.ReadExactly(bytes);
            var floats = MemoryMarshal.Cast<byte, float>(bytes).ToArray();
            if (floats.Length == Dimensions) weights = floats;
            else bias = floats[0];
        }
        if (weights == null || bias == null) throw new InvalidDataException("Bewertungsmodell hat nicht das erwartete Format (Linear 512 → 1).");
        return (weights, bias.Value);
    }

    public void Dispose() => _session.Dispose();
}
