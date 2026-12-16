using System.Numerics.Tensors;

namespace ImageCommander.Logic.Recognition.Faces;

public sealed record GroupingResult(int Suggested, int Groups, int GroupedFaces, int Unassigned);

/// <summary>Groups faces by similarity and suggests named people for new faces. Works on the fingerprints only.</summary>
public static class FaceClusterer
{
    /// <summary>Two faces join a group above this similarity. Strict on purpose: a group should be one person;
    /// two groups of the same person are merged by giving them the same name.</summary>
    public const float GroupThreshold = 0.5f;

    /// <summary>A new face is suggested for a person if it is this similar to one of the person's confirmed faces…</summary>
    public const float SuggestThreshold = 0.5f;

    /// <summary>…and clearly closer to that person than to the next one.</summary>
    public const float SuggestMargin = 0.05f;

    private const int Neighbours = 20;
    private const int Iterations = 30;

    /// <summary>Suggests people for unnamed faces, then regroups the remaining unnamed faces.</summary>
    public static GroupingResult Refresh(PhotoIndex index, CancellationToken ct = default)
    {
        int suggested = SuggestPersons(index, ct);
        var vectors = index.FaceVectors().Where(v => v.PersonId == null).ToList();
        var labels = Cluster(vectors.Select(v => v.Embedding).ToList(), GroupThreshold, ct);
        index.SetClusters(vectors.Select((v, i) => (v.Id, labels[i])).ToList());
        var sizes = labels.GroupBy(l => l).Select(g => g.Count()).ToList();
        return new GroupingResult(suggested, sizes.Count(n => n >= 2), sizes.Where(n => n >= 2).Sum(), vectors.Count);
    }

    /// <summary>Gives unnamed faces a suggested person, from the person's confirmed faces. Returns how many.</summary>
    public static int SuggestPersons(PhotoIndex index, CancellationToken ct = default)
    {
        var all = index.FaceVectors();
        var known = all.Where(v => v.PersonId != null && v.Confirmed).ToList();
        var open = all.Where(v => v.PersonId == null).ToList();
        if (known.Count == 0 || open.Count == 0) return 0;

        var suggestions = Suggest(open, known, index.Rejections(), ct);
        index.SuggestPersons(suggestions);
        return suggestions.Count;
    }

    public static List<(long FaceId, long PersonId)> Suggest(
        IReadOnlyList<FaceVector> open,
        IReadOnlyList<FaceVector> confirmed,
        IReadOnlySet<(long FaceId, long PersonId)> rejections,
        CancellationToken ct = default)
    {
        var people = confirmed.GroupBy(v => v.PersonId!.Value).Select(g => (Id: g.Key, Faces: g.Select(v => v.Embedding).ToArray())).ToArray();
        var result = new (long, long)?[open.Count];
        Parallel.For(0, open.Count, new ParallelOptions { CancellationToken = ct }, i =>
        {
            var face = open[i];
            float best = -1, second = -1;
            long bestPerson = 0;
            foreach (var (id, faces) in people)
            {
                if (rejections.Contains((face.Id, id))) continue;
                float s = -1;
                foreach (var f in faces) s = Math.Max(s, TensorPrimitives.Dot(face.Embedding, f));
                if (s > best) { second = best; best = s; bestPerson = id; }
                else if (s > second) second = s;
            }
            if (best >= SuggestThreshold && best - second >= SuggestMargin) result[i] = (face.Id, bestPerson);
        });
        return result.Where(r => r != null).Select(r => r!.Value).ToList();
    }

    /// <summary>Groups fingerprints: each face is linked to its most similar faces above <paramref name="threshold"/>,
    /// then "Chinese whispers" lets every face take the group most of its links point to. Returns a group per face.</summary>
    public static int[] Cluster(IReadOnlyList<float[]> vectors, float threshold, CancellationToken ct = default)
    {
        int n = vectors.Count;
        var neighbours = new (int Index, float Similarity)[n][];
        Parallel.For(0, n, new ParallelOptions { CancellationToken = ct }, i =>
        {
            var best = new List<(int, float)>(Neighbours + 1);
            var v = vectors[i];
            for (int j = 0; j < n; j++)
            {
                if (j == i) continue;
                float s = TensorPrimitives.Dot(v, vectors[j]);
                if (s < threshold) continue;
                if (best.Count == Neighbours && s <= best[^1].Item2) continue;
                int at = best.FindIndex(b => b.Item2 < s);
                best.Insert(at < 0 ? best.Count : at, (j, s));
                if (best.Count > Neighbours) best.RemoveAt(best.Count - 1);
            }
            neighbours[i] = best.ToArray();
        });

        // links go both ways
        var edges = new List<(int, float)>[n];
        for (int i = 0; i < n; i++) edges[i] = new List<(int, float)>(neighbours[i]);
        for (int i = 0; i < n; i++)
            foreach (var (j, s) in neighbours[i])
                if (!neighbours[j].Any(e => e.Index == i)) edges[j].Add((i, s));

        var labels = Enumerable.Range(0, n).ToArray();
        var order = Enumerable.Range(0, n).ToArray();
        var random = new Random(42); // same input, same groups
        var weights = new Dictionary<int, float>();
        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            ct.ThrowIfCancellationRequested();
            random.Shuffle(order);
            bool changed = false;
            foreach (int i in order)
            {
                if (edges[i].Count == 0) continue;
                weights.Clear();
                foreach (var (j, s) in edges[i])
                    weights[labels[j]] = weights.GetValueOrDefault(labels[j]) + s;
                int bestLabel = labels[i];
                float bestWeight = -1;
                foreach (var (label, w) in weights)
                    if (w > bestWeight || (w == bestWeight && label < bestLabel)) { bestWeight = w; bestLabel = label; }
                if (bestLabel != labels[i]) { labels[i] = bestLabel; changed = true; }
            }
            if (!changed) break;
        }

        // number the groups 1, 2, 3… by size, largest first
        var numbering = labels.GroupBy(l => l).OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select((g, k) => (g.Key, Number: k + 1)).ToDictionary(x => x.Key, x => x.Number);
        return labels.Select(l => numbering[l]).ToArray();
    }
}
