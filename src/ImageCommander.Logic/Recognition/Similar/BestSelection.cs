namespace ImageCommander.Logic.Recognition.Similar;

/// <summary>Picks the best pictures of a set (a year, an album, a person) for a review: highest rated and sharp
/// first, but no two that look alike (bursts, the same motif twice) and spread over the days, so one day with many
/// good pictures does not fill the whole selection.</summary>
public static class BestSelection
{
    /// <summary>Two pictures with embeddings at least this alike count as the same motif.</summary>
    public const float SameMotif = 0.90f;

    /// <summary>Each picture already picked from the same day lowers the others of that day by this (score 1–10).</summary>
    public const float SameDayPenalty = 0.35f;

    /// <returns>Up to <paramref name="count"/> pictures, in capture order.</returns>
    public static List<SimilarityItem> Pick(IEnumerable<SimilarityItem> items, int count, CancellationToken ct = default)
    {
        var candidates = items
            .Where(i => i.Aesthetic != null)
            .DistinctBy(i => (i.Crc, i.Size))
            .Select(i => (Item: i, Score: i.Aesthetic!.Value - (i.IsSharp ? 0 : 3)))
            .OrderByDescending(c => c.Score)
            .Take(Math.Max(count * 60, 3000)) // far enough down: lower ones would not be picked anyway
            .ToList();

        var picked = new List<SimilarityItem>();
        var perDay = new Dictionary<DateOnly, int>();
        var done = new bool[candidates.Count];
        while (picked.Count < count)
        {
            ct.ThrowIfCancellationRequested();
            int best = -1;
            float bestValue = float.MinValue;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (done[i]) continue;
                var (item, score) = candidates[i];
                float value = score - SameDayPenalty * perDay.GetValueOrDefault(DateOnly.FromDateTime(item.Taken));
                if (value > bestValue) { bestValue = value; best = i; }
            }
            if (best < 0) break;
            done[best] = true;
            var chosen = candidates[best].Item;
            if (picked.Any(p => LookAlike(p, chosen))) continue;
            picked.Add(chosen);
            var day = DateOnly.FromDateTime(chosen.Taken);
            perDay[day] = perDay.GetValueOrDefault(day) + 1;
        }
        return picked.OrderBy(p => p.Taken).ToList();
    }

    internal static bool LookAlike(SimilarityItem a, SimilarityItem b)
    {
        if (a.Embedding != null && b.Embedding != null) return SimilarPictures.Cosine(a.Embedding, b.Embedding) >= SameMotif;
        return a.Hash != 0 && b.Hash != 0 && PerceptualHash.Distance(a.Hash, b.Hash) <= 10;
    }
}
