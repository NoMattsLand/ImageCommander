using ImageCommander.Logic.Recognition.Quality;
using ImageCommander.Logic.Recognition.Similar;
using Microsoft.Data.Sqlite;

namespace ImageCommander.Logic.Recognition;

/// <summary>Rating of one picture content (CRC and size), ready to be stored. A null <paramref name="Result"/>:
/// the picture could not be decoded; it is stored without scores so it is not tried again.</summary>
public sealed record QualityScan(string Crc, long Size, QualityResult? Result);

/// <summary>Which pictures the quality filter of Bilder ansehen lets through.</summary>
public enum QualityLevel
{
    All = 0,
    /// <summary>The best <see cref="PhotoIndex.GoodPercent"/> % of the sharp, rated pictures of the archive.</summary>
    Good = 1,
    /// <summary>The best <see cref="PhotoIndex.BestPercent"/> %.</summary>
    Best = 2,
}

/// <param name="Rated">Pictures in the archive with a score (copies count each).</param>
/// <param name="Blurry">Of those, the ones below the sharpness threshold.</param>
public sealed record QualityStats(int Pictures, int Rated, int Blurry);

/// <summary>Aesthetic score and sharpness per picture content in <c>_photo-index.db</c>, like the faces.</summary>
public sealed partial class PhotoIndex
{
    public const int GoodPercent = 30;
    public const int BestPercent = 10;

    private static void CreateQualityTables(SqliteConnection c) => Execute(c, """
        CREATE TABLE IF NOT EXISTS quality_scans (
            crc       TEXT NOT NULL,
            size      INTEGER NOT NULL,
            aesthetic REAL,
            sharpness REAL,
            model     TEXT NOT NULL,
            PRIMARY KEY (crc, size)
        );
        CREATE INDEX IF NOT EXISTS ix_quality_aesthetic ON quality_scans(aesthetic);
        """);

    /// <summary>For "Ähnliche Bilder", stored by the same rating pass (null in ratings from before).</summary>
    private static void AddSimilarityColumns(SqliteConnection c)
    {
        AddColumn(c, "quality_scans", "dhash", "INTEGER");
        AddColumn(c, "quality_scans", "embedding", "BLOB");
    }

    /// <summary>Picture contents already rated with <paramref name="model"/>. With <paramref name="withSimilarity"/>,
    /// ratings from before "Ähnliche Bilder" (no hash and embedding stored) do not count, so they are rated again.</summary>
    public HashSet<(string Crc, long Size)> RatedContents(string model, bool withSimilarity = false)
    {
        var set = new HashSet<(string, long)>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT crc, size FROM quality_scans WHERE model = $model"
            + (withSimilarity ? " AND (aesthetic IS NULL OR embedding IS NOT NULL)" : "");
        cmd.Parameters.AddWithValue("$model", model);
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add((r.GetString(0), r.GetInt64(1)));
        return set;
    }

    public void SaveQualityScans(IReadOnlyCollection<QualityScan> scans, string model)
    {
        if (scans.Count == 0) return;
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO quality_scans (crc, size, aesthetic, sharpness, model, dhash, embedding)
            VALUES ($crc, $size, $aesthetic, $sharpness, $model, $dhash, $embedding)
            ON CONFLICT(crc, size) DO UPDATE SET aesthetic = excluded.aesthetic, sharpness = excluded.sharpness, model = excluded.model,
                dhash = excluded.dhash, embedding = excluded.embedding
            """;
        var crc = AddParameter(cmd, "$crc");
        var size = AddParameter(cmd, "$size");
        var aesthetic = AddParameter(cmd, "$aesthetic");
        var sharpness = AddParameter(cmd, "$sharpness");
        var dhash = AddParameter(cmd, "$dhash");
        var embedding = AddParameter(cmd, "$embedding");
        cmd.Parameters.AddWithValue("$model", model);
        foreach (var scan in scans)
        {
            crc.Value = scan.Crc;
            size.Value = scan.Size;
            aesthetic.Value = (object?)scan.Result?.Aesthetic ?? DBNull.Value;
            sharpness.Value = (object?)scan.Result?.Sharpness ?? DBNull.Value;
            dhash.Value = scan.Result?.Hash is { } h ? unchecked((long)h) : DBNull.Value;
            embedding.Value = scan.Result?.Embedding is { } e ? EmbeddingCodec.ToBytes(e) : DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public QualityStats QualityStatistics()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT COUNT(*) FROM photos),
                   COUNT(q.crc), COALESCE(SUM(q.sharpness < $blur), 0)
            FROM photos p JOIN quality_scans q ON q.crc = p.crc AND q.size = p.size
            WHERE q.aesthetic IS NOT NULL
            """;
        cmd.Parameters.AddWithValue("$blur", PictureQuality.BlurThreshold);
        using var r = cmd.ExecuteReader();
        r.Read();
        return new QualityStats(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2));
    }

    private const string QualityInArchive = "EXISTS (SELECT 1 FROM photos qp WHERE qp.crc = q.crc AND qp.size = q.size)";

    /// <summary>The lowest score that still belongs to the best <paramref name="percent"/> % of the sharp, rated pictures
    /// in the archive; null if none is rated. Relative to the archive, because the model's absolute scores are made for
    /// pictures from the web and most family photos land close together.</summary>
    private static double? QualityThreshold(SqliteConnection c, int percent)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT COUNT(*) FROM quality_scans q
            WHERE q.aesthetic IS NOT NULL AND q.sharpness >= $blur AND {QualityInArchive}
            """;
        cmd.Parameters.AddWithValue("$blur", PictureQuality.BlurThreshold);
        int count = Convert.ToInt32(cmd.ExecuteScalar());
        if (count == 0) return null;
        int offset = Math.Max(0, (int)Math.Ceiling(count * percent / 100.0) - 1);
        cmd.CommandText = $"""
            SELECT q.aesthetic FROM quality_scans q
            WHERE q.aesthetic IS NOT NULL AND q.sharpness >= $blur AND {QualityInArchive}
            ORDER BY q.aesthetic DESC LIMIT 1 OFFSET {offset}
            """;
        return Convert.ToDouble(cmd.ExecuteScalar());
    }

    /// <summary>SQL condition on <c>photos</c> for the quality filter; adds its parameters to <paramref name="cmd"/>.</summary>
    private static string QualityCondition(QualityLevel level, SqliteCommand cmd)
    {
        var threshold = QualityThreshold(cmd.Connection!, level == QualityLevel.Best ? BestPercent : GoodPercent);
        if (threshold == null) return "0"; // nothing rated yet: nothing is "good"
        cmd.Parameters.AddWithValue("$qualityMin", threshold.Value);
        cmd.Parameters.AddWithValue("$qualityBlur", PictureQuality.BlurThreshold);
        return """
            (photos.crc, photos.size) IN (SELECT gq.crc, gq.size FROM quality_scans gq
                                          WHERE gq.aesthetic >= $qualityMin AND gq.sharpness >= $qualityBlur)
            """;
    }

    /// <summary>Rated at least <paramref name="stars"/> of 10 (the AI score, 1–10), sharp or not.</summary>
    private static string StarsCondition(int stars, SqliteCommand cmd)
    {
        cmd.Parameters.AddWithValue("$minStars", Math.Clamp(stars, 1, 10));
        return "(photos.crc, photos.size) IN (SELECT sq2.crc, sq2.size FROM quality_scans sq2 WHERE sq2.aesthetic >= $minStars)";
    }

    /// <summary>Sort key for "Beste zuerst": the score, blurry pictures behind all sharp ones, unrated ones last.</summary>
    private static string QualityOrder(SqliteCommand cmd)
    {
        if (!cmd.Parameters.Contains("$orderBlur")) cmd.Parameters.AddWithValue("$orderBlur", PictureQuality.BlurThreshold);
        return """
            (SELECT CASE WHEN oq.sharpness >= $orderBlur THEN oq.aesthetic ELSE oq.aesthetic - 100 END
             FROM quality_scans oq WHERE oq.crc = photos.crc AND oq.size = photos.size) DESC NULLS LAST
            """;
    }
}
