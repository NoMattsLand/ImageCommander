using ImageCommander.Logic.Recognition.Quality;
using ImageCommander.Logic.Recognition.Similar;

namespace ImageCommander.Logic.Recognition.Content;

/// <summary>A kind of picture that is rarely worth keeping in a photo archive.</summary>
/// <param name="Prompts">English descriptions CLIP compares the pictures with.</param>
/// <param name="Strictness">Added to the confidence a picture needs (accidental shots are easily confused with
/// dim but wanted pictures, so they need more).</param>
public sealed record JunkKind(string Name, string Description, IReadOnlyList<string> Prompts, float Strictness = 0f);

public sealed record JunkHit(SimilarityItem Picture, JunkKind Kind, float Confidence);

/// <summary>Finds screenshots, photos of documents and receipts, memes and accidental shots among the rated pictures,
/// by CLIP zero-shot classification: each picture's embedding is compared with descriptions of these kinds and of
/// ordinary photos; it counts as junk if a junk description clearly wins. Blurry pictures come from the rating.</summary>
public static class JunkFinder
{
    public static readonly JunkKind Screenshots = new("Bildschirmfotos", "Screenshots vom Handy oder PC",
        ["a screenshot of a phone screen", "a screenshot of a chat conversation", "a screenshot of a website", "a screenshot of an app"]);

    public static readonly JunkKind Documents = new("Dokumente und Belege", "Fotos von Papieren, Quittungen, Formularen, Tafeln",
        ["a photo of a document", "a photo of a receipt", "a photo of a printed page with text", "a photo of a form", "a photo of a whiteboard"]);

    public static readonly JunkKind Memes = new("Sprüche und Memes", "Bilder mit Text, Grußbilder, Memes (oft aus WhatsApp)",
        ["a meme with text", "a picture with a quote written on it", "a greeting card image with text", "a cartoon"]);

    public static readonly JunkKind Accidental = new("Versehentliche Fotos", "Dunkle, verwackelte oder aus Versehen ausgelöste Bilder",
        ["a completely dark photo", "a black image", "a photo taken by accident", "a photo of the inside of a pocket", "a photo of a finger covering the lens"], Strictness: 0.15f);

    public static readonly JunkKind Blurry = new("Unscharf", "Laut Bewertung unscharf (verwackelt oder nicht fokussiert)", []);

    public static IReadOnlyList<JunkKind> Kinds { get; } = [Screenshots, Documents, Memes, Accidental];

    /// <summary>What an ordinary family photo shows; a junk kind must beat all of these together.</summary>
    public static readonly string[] Ordinary =
    [
        "a photo of people", "a photo of a family", "a photo of a child", "a photo of a baby", "a selfie", "a group photo",
        "a photo of a landscape", "a photo of a city street", "a photo of a building", "a photo of food", "a photo of a pet",
        "a photo of an animal", "a photo of a room", "a photo of a party", "a photo of nature", "a photo of flowers",
        "a photo of the beach", "a photo of a car", "a photo of the sky", "a photo of a garden",
    ];

    /// <summary>CLIP's own scale for turning cosines into probabilities.</summary>
    private const float LogitScale = 100f;

    /// <summary>Text embeddings of all descriptions, in the order <see cref="Kinds"/> then <see cref="Ordinary"/>.</summary>
    public sealed record Prompts(IReadOnlyList<(JunkKind? Kind, float[] Vector)> Entries);

    public static Prompts Embed(Func<string, float[]> embed) => new(
        Kinds.SelectMany(k => k.Prompts.Select(p => ((JunkKind?)k, embed(p))))
            .Concat(Ordinary.Select(p => ((JunkKind?)null, embed(p))))
            .ToList());

    /// <param name="minConfidence">How sure the model must be (share of the probability on one junk kind).</param>
    public static List<JunkHit> Find(IEnumerable<SimilarityItem> items, Prompts prompts, float minConfidence = 0.6f, CancellationToken ct = default)
    {
        var hits = new List<JunkHit>();
        var logits = new float[prompts.Entries.Count];
        int n = 0;
        foreach (var item in items.DistinctBy(i => (i.Crc, i.Size)))
        {
            if ((++n & 1023) == 0) ct.ThrowIfCancellationRequested();
            if (item.Embedding is { } e)
            {
                var (kind, confidence) = Classify(e, prompts, logits);
                if (kind != null && confidence >= minConfidence + kind.Strictness)
                {
                    hits.Add(new JunkHit(item, kind, confidence));
                    continue;
                }
            }
            if (item.Sharpness is { } s && s < PictureQuality.BlurThreshold)
                hits.Add(new JunkHit(item, Blurry, 1f));
        }
        return hits;
    }

    /// <summary>The junk kind with the highest share of the probability, and that share; null kind if ordinary wins.</summary>
    public static (JunkKind? Kind, float Confidence) Classify(float[] embedding, Prompts prompts, float[]? buffer = null)
    {
        var entries = prompts.Entries;
        var logits = buffer ?? new float[entries.Count];
        float max = float.MinValue;
        for (int i = 0; i < entries.Count; i++)
        {
            logits[i] = LogitScale * SimilarPictures.Cosine(embedding, entries[i].Vector);
            max = Math.Max(max, logits[i]);
        }
        double total = 0, ordinary = 0;
        var perKind = new Dictionary<JunkKind, double>();
        for (int i = 0; i < entries.Count; i++)
        {
            double p = Math.Exp(logits[i] - max);
            total += p;
            if (entries[i].Kind is { } k) perKind[k] = perKind.GetValueOrDefault(k) + p;
            else ordinary += p;
        }
        if (perKind.Count == 0) return (null, 0);
        var best = perKind.MaxBy(kv => kv.Value);
        return best.Value > ordinary ? (best.Key, (float)(best.Value / total)) : (null, (float)(best.Value / total));
    }
}
