using System.Globalization;
using ImageCommander.Logic.Recognition.Similar;

namespace ImageCommander.Logic.Recognition;

/// <param name="Rated">Rated pictures in the archive (each content once).</param>
/// <param name="WithHash">Of those, the ones with the hash and CLIP embedding "Ähnliche Bilder" compares.</param>
public sealed record SimilarityStats(int Rated, int WithHash);

/// <summary>What "Ähnliche Bilder" compares: hash and CLIP embedding, stored with the rating of each picture content.</summary>
public sealed partial class PhotoIndex
{
    /// <summary>Every picture of the archive with a stored hash (never those showing a hidden person); one entry per
    /// file, so copies of a content appear under each of their names.</summary>
    public List<SimilarityItem> SimilarityItems(CancellationToken ct = default) => ReadSimilarityItems(null, ct);

    /// <summary>The rated pictures matching <paramref name="query"/> (its limit and order are ignored), with a hash of
    /// 0 if the picture was rated before hashes were stored.</summary>
    public List<SimilarityItem> RatedItems(PhotoQuery query, CancellationToken ct = default) => ReadSimilarityItems(query, ct);

    private List<SimilarityItem> ReadSimilarityItems(PhotoQuery? query, CancellationToken ct)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        var filter = query == null ? $"q.dhash IS NOT NULL AND {NotHidden("photos")}" : $"q.aesthetic IS NOT NULL AND {Condition(query, cmd)}";
        cmd.CommandText = $"""
            SELECT photos.path, photos.crc, photos.size, photos.taken, photos.date_source, photos.lat, photos.lon,
                   COALESCE(photos.place, photos.city), q.dhash, q.embedding, q.aesthetic, q.sharpness, photos.width, photos.height
            FROM photos JOIN quality_scans q ON q.crc = photos.crc AND q.size = photos.size
            WHERE {filter}
            """;
        var list = new List<SimilarityItem>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if ((list.Count & 1023) == 0) ct.ThrowIfCancellationRequested();
            list.Add(new SimilarityItem(
                r.GetString(0),
                r.GetString(1),
                r.GetInt64(2),
                DateTime.ParseExact(r.GetString(3), TimeFormat, CultureInfo.InvariantCulture),
                (DateSource)r.GetInt32(4),
                r.IsDBNull(5) ? null : r.GetDouble(5),
                r.IsDBNull(6) ? null : r.GetDouble(6),
                r.IsDBNull(7) ? null : r.GetString(7),
                r.IsDBNull(8) ? 0UL : unchecked((ulong)r.GetInt64(8)),
                r.IsDBNull(9) ? null : EmbeddingCodec.FromBytes((byte[])r[9]),
                r.IsDBNull(10) ? null : r.GetFloat(10),
                r.IsDBNull(11) ? null : r.GetFloat(11),
                r.IsDBNull(12) ? null : r.GetInt32(12),
                r.IsDBNull(13) ? null : r.GetInt32(13)));
        }
        return list;
    }

    public SimilarityStats SimilarityStatistics()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT COUNT(*), COALESCE(SUM(q.embedding IS NOT NULL), 0) FROM quality_scans q
            WHERE q.aesthetic IS NOT NULL AND {QualityInArchive}
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return new SimilarityStats(r.GetInt32(0), r.GetInt32(1));
    }
}
