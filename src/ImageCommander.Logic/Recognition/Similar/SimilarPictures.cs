using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Quality;

namespace ImageCommander.Logic.Recognition.Similar;

/// <summary>One picture content as "Ähnliche Bilder" compares it (from <see cref="PhotoIndex.SimilarityItems"/>).</summary>
/// <param name="Embedding">CLIP embedding, length 1; null if the picture was rated before embeddings were stored.</param>
public sealed record SimilarityItem(
    string RelativePath,
    string Crc,
    long Size,
    DateTime Taken,
    DateSource Source,
    double? Latitude,
    double? Longitude,
    string? Place,
    ulong Hash,
    float[]? Embedding,
    float? Aesthetic,
    float? Sharpness,
    int? Width = null,
    int? Height = null)
{
    public bool IsSharp => Sharpness is not { } s || s >= PictureQuality.BlurThreshold;
}

/// <summary>When two pictures count as similar.</summary>
/// <param name="Window">Only pictures taken at most this far apart are compared.</param>
/// <param name="MaxHashDistance">Similar if the difference hashes differ in at most this many of 64 bits (near copies, bursts).</param>
/// <param name="MinCosine">Or if the CLIP embeddings are at least this similar (same scene, other framing).</param>
/// <param name="MaxDistanceKm">Pictures with GPS positions further apart than this are never similar.</param>
public sealed record SimilarityOptions(TimeSpan Window, int MaxHashDistance, float MinCosine, double MaxDistanceKm = 1.0)
{
    public static SimilarityOptions Strict(TimeSpan window) => new(window, 6, 0.95f);
    public static SimilarityOptions Normal(TimeSpan window) => new(window, 10, 0.92f);
    public static SimilarityOptions Loose(TimeSpan window) => new(window, 14, 0.85f);
}

/// <summary>Pictures that are close in time and alike; <see cref="Best"/> is the one to keep.</summary>
public sealed record SimilarGroup(IReadOnlyList<SimilarityItem> Pictures, SimilarityItem Best)
{
    public DateTime First => Pictures.Min(p => p.Taken);
    public DateTime Last => Pictures.Max(p => p.Taken);
}

public sealed record SimilarHit(SimilarityItem Picture, float Score, float Similarity);

/// <summary>Finds series of similar pictures: bursts, the same motif taken several times, recompressed copies.</summary>
public static class SimilarPictures
{
    /// <summary>Groups pictures taken within <see cref="SimilarityOptions.Window"/> of each other that look alike.
    /// Pictures dated only by their file date are left out: that date is often the copy time, not the capture time.
    /// Copies of one content count once. Groups are newest first; the pictures in a group in capture order.</summary>
    public static List<SimilarGroup> FindGroups(IEnumerable<SimilarityItem> items, SimilarityOptions options, CancellationToken ct = default)
    {
        var list = items
            .Where(i => i.Source != DateSource.FileDate)
            .DistinctBy(i => (i.Crc, i.Size))
            .OrderBy(i => i.Taken).ThenBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var parent = Enumerable.Range(0, list.Count).ToArray();
        int Find(int x)
        {
            while (parent[x] != x) x = parent[x] = parent[parent[x]];
            return x;
        }

        for (int i = 0; i < list.Count; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            var a = list[i];
            for (int j = i + 1; j < list.Count && list[j].Taken - a.Taken <= options.Window; j++)
            {
                if (!AreSimilar(a, list[j], options)) continue;
                int ra = Find(i), rb = Find(j);
                if (ra != rb) parent[rb] = ra;
            }
        }

        return Enumerable.Range(0, list.Count)
            .GroupBy(Find)
            .Where(g => g.Count() > 1)
            .Select(g =>
            {
                var pictures = g.Select(i => list[i]).ToList();
                return new SimilarGroup(pictures, PickBest(pictures));
            })
            .OrderByDescending(g => g.First)
            .ToList();
    }

    public static bool AreSimilar(SimilarityItem a, SimilarityItem b, SimilarityOptions options)
    {
        if (a.Latitude is { } la && a.Longitude is { } lo && b.Latitude is { } lb && b.Longitude is { } lob
            && DistanceKm(la, lo, lb, lob) > options.MaxDistanceKm)
            return false;
        if (PerceptualHash.Distance(a.Hash, b.Hash) <= options.MaxHashDistance) return true;
        return a.Embedding != null && b.Embedding != null && Cosine(a.Embedding, b.Embedding) >= options.MinCosine;
    }

    /// <summary>The one to keep: sharp before blurry, then the best rated, then the largest, then the first taken.</summary>
    public static SimilarityItem PickBest(IReadOnlyCollection<SimilarityItem> pictures) => pictures
        .OrderByDescending(p => p.IsSharp)
        .ThenByDescending(p => p.Aesthetic ?? float.MinValue)
        .ThenByDescending(p => (long)(p.Width ?? 0) * (p.Height ?? 0))
        .ThenBy(p => p.Taken)
        .First();

    /// <summary>The pictures of the whole archive that look most like <paramref name="target"/>, best first.
    /// With <paramref name="timeWeight"/> above 0, pictures taken around the same time move up (0.05: a picture
    /// taken a year apart needs about 0.13 more similarity to stay level with one from the same day).
    /// Copies of the target itself are left out.</summary>
    public static List<SimilarHit> MoreLike(SimilarityItem target, IEnumerable<SimilarityItem> items, int limit = 60, float timeWeight = 0f)
    {
        return items
            .Where(i => !(i.Crc == target.Crc && i.Size == target.Size))
            .DistinctBy(i => (i.Crc, i.Size))
            .Select(i =>
            {
                float sim = Similarity(target, i);
                double days = Math.Abs((i.Taken - target.Taken).TotalDays);
                float score = sim - timeWeight * (float)Math.Log10(1 + days);
                return new SimilarHit(i, score, sim);
            })
            .OrderByDescending(h => h.Score)
            .Take(Math.Max(1, limit))
            .ToList();
    }

    /// <summary>How alike two pictures look, about 0–1: the CLIP cosine if both have embeddings, else from the hash.</summary>
    public static float Similarity(SimilarityItem a, SimilarityItem b) =>
        a.Embedding != null && b.Embedding != null
            ? Cosine(a.Embedding, b.Embedding)
            : 1f - PerceptualHash.Distance(a.Hash, b.Hash) / 32f; // 0 bits: 1, 32 bits (unrelated): 0

    public static float Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b) => TensorPrimitives.Dot(a, b);

    public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371.0;
        double dLat = double.DegreesToRadians(lat2 - lat1), dLon = double.DegreesToRadians(lon2 - lon1);
        double h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                 + Math.Cos(double.DegreesToRadians(lat1)) * Math.Cos(double.DegreesToRadians(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }
}

/// <summary>Embeddings are stored as 16-bit floats (1 KB per picture instead of 2); plenty for comparing them.</summary>
public static class EmbeddingCodec
{
    public static byte[] ToBytes(float[] embedding)
    {
        var halves = new Half[embedding.Length];
        for (int i = 0; i < halves.Length; i++) halves[i] = (Half)embedding[i];
        return MemoryMarshal.AsBytes(halves.AsSpan()).ToArray();
    }

    public static float[] FromBytes(byte[] bytes)
    {
        var halves = MemoryMarshal.Cast<byte, Half>(bytes);
        var result = new float[halves.Length];
        for (int i = 0; i < result.Length; i++) result[i] = (float)halves[i];
        Faces.FaceEmbedder.Normalize(result); // length 1 again after rounding
        return result;
    }
}
