using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace ImageCommander.Logic.Recognition;

/// <summary>Search by what a picture shows: pictures whose CLIP embedding (stored by the rating) points at least
/// <paramref name="MinScore"/> in the direction of <paramref name="Vector"/> (a text or other pictures).</summary>
public sealed record ContentFilter(float[] Vector, float MinScore);

/// <summary>A rectangle on the map (degrees); <see cref="West"/> &gt; <see cref="East"/> crosses the date line.</summary>
public sealed record GeoArea(double South, double West, double North, double East)
{
    public bool Contains(double lat, double lon) =>
        lat >= South && lat <= North && (West <= East ? lon >= West && lon <= East : lon >= West || lon <= East);
}

/// <summary>Content search, map area and "on this day" for <see cref="PhotoQuery"/>.</summary>
public sealed partial class PhotoIndex
{
    private const string ContentFunction = "clipsim";

    /// <summary>Cosine of a stored embedding (16-bit floats) with the query vector.</summary>
    internal static float ContentScore(byte[]? blob, float[] vector)
    {
        if (blob == null || blob.Length != vector.Length * 2) return -1f;
        var halves = MemoryMarshal.Cast<byte, Half>(blob);
        float dot = 0;
        for (int i = 0; i < vector.Length; i++) dot += (float)halves[i] * vector[i];
        return dot;
    }

    private static void RegisterContent(SqliteConnection c, float[] vector) =>
        c.CreateFunction<byte[]?, double>(ContentFunction, b => ContentScore(b, vector), isDeterministic: true);

    /// <summary>The extra conditions of a query that the base filters do not know: content, area, day and second person.</summary>
    private static void ExtraConditions(PhotoQuery query, SqliteCommand cmd, List<string> where, Skip skip)
    {
        if (query.Content is { } content)
        {
            RegisterContent(cmd.Connection!, content.Vector);
            where.Add($"""
                (photos.crc, photos.size) IN (SELECT cq.crc, cq.size FROM quality_scans cq
                                              WHERE cq.embedding IS NOT NULL AND {ContentFunction}(cq.embedding) >= $contentMin)
                """);
            cmd.Parameters.AddWithValue("$contentMin", content.MinScore);
        }
        if (query.Area is { } area)
        {
            where.Add(area.West <= area.East
                ? "photos.lat BETWEEN $south AND $north AND photos.lon BETWEEN $west AND $east"
                : "photos.lat BETWEEN $south AND $north AND (photos.lon >= $west OR photos.lon <= $east)");
            cmd.Parameters.AddWithValue("$south", area.South);
            cmd.Parameters.AddWithValue("$north", area.North);
            cmd.Parameters.AddWithValue("$west", area.West);
            cmd.Parameters.AddWithValue("$east", area.East);
        }
        if (query.OnThisDay is { } day && !skip.HasFlag(Skip.Dates))
        {
            // the same calendar day in earlier years; a date from the file date is often only the copy time
            where.Add("substr(photos.taken, 6, 5) = $monthDay AND photos.taken < $dayStart AND photos.date_source <> 2");
            cmd.Parameters.AddWithValue("$monthDay", day.ToString("MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$dayStart", new DateTime(day.Year, 1, 1).ToString(TimeFormat, CultureInfo.InvariantCulture));
        }
        if (query.SecondPersonId is { } second && !skip.HasFlag(Skip.Person))
        {
            where.Add("(photos.crc, photos.size) IN (SELECT pf2.crc, pf2.size FROM faces pf2 WHERE pf2.person_id = $person2)");
            cmd.Parameters.AddWithValue("$person2", second);
        }
    }

    /// <summary>The best score any picture of the archive reaches for <paramref name="vector"/>; null if no picture
    /// has an embedding yet. Text scores of CLIP are low and differ from word to word (0.25–0.35 for a good match),
    /// so the threshold of a search is set relative to this.</summary>
    public float? ContentTopScore(float[] vector)
    {
        using var c = Open();
        RegisterContent(c, vector);
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT MAX({ContentFunction}(q.embedding)) FROM quality_scans q
            WHERE q.embedding IS NOT NULL AND {QualityInArchive} AND {NotHidden("q")}
            """;
        var result = cmd.ExecuteScalar();
        return result is null or DBNull ? null : Convert.ToSingle(result, CultureInfo.InvariantCulture);
    }

    /// <summary>Stored embeddings of the given files (each content once); files not rated yet are left out.</summary>
    public List<float[]> EmbeddingsOf(IEnumerable<string> relativePaths)
    {
        var list = new List<float[]>();
        var seen = new HashSet<(string, long)>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT q.crc, q.size, q.embedding FROM photos p JOIN quality_scans q ON q.crc = p.crc AND q.size = p.size
            WHERE p.path = $path AND q.embedding IS NOT NULL
            """;
        var p = cmd.Parameters.Add("$path", SqliteType.Text);
        foreach (var path in relativePaths)
        {
            p.Value = path;
            using var r = cmd.ExecuteReader();
            if (r.Read() && seen.Add((r.GetString(0), r.GetInt64(1))))
                list.Add(Similar.EmbeddingCodec.FromBytes((byte[])r[2]));
        }
        return list;
    }

    /// <summary>Number of pictures taken on this calendar day in earlier years, and in how many years.</summary>
    public (int Pictures, int Years) OnThisDayCount(DateTime day)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT COUNT(*), COUNT(DISTINCT substr(photos.taken, 1, 4)) FROM photos
            WHERE {Condition(new PhotoQuery(OnThisDay: day), cmd)}
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt32(0), r.GetInt32(1));
    }
}

/// <summary>What the event search and the map read.</summary>
public sealed partial class PhotoIndex
{
    /// <summary>Every picture with a capture time from the camera or the file name (never those showing a hidden
    /// person); the file date is often only the copy time.</summary>
    public List<Events.TimelineItem> TimelineItems(CancellationToken ct = default)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT photos.path, photos.taken, photos.lat, photos.lon, COALESCE(photos.city, photos.place), photos.country, q.aesthetic
            FROM photos LEFT JOIN quality_scans q ON q.crc = photos.crc AND q.size = photos.size
            WHERE photos.date_source <> 2 AND {NotHidden("photos")}
            """;
        var list = new List<Events.TimelineItem>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if ((list.Count & 4095) == 0) ct.ThrowIfCancellationRequested();
            list.Add(new Events.TimelineItem(r.GetString(0),
                DateTime.ParseExact(r.GetString(1), TimeFormat, CultureInfo.InvariantCulture),
                r.IsDBNull(2) ? null : r.GetDouble(2), r.IsDBNull(3) ? null : r.GetDouble(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
                r.IsDBNull(6) ? null : r.GetFloat(6)));
        }
        return list;
    }

    /// <summary>Position of every picture with GPS (never those showing a hidden person), for the map.</summary>
    public List<(double Lat, double Lon)> Positions()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT lat, lon FROM photos WHERE lat IS NOT NULL AND lon IS NOT NULL AND {NotHidden("photos")}";
        var list = new List<(double, double)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetDouble(0), r.GetDouble(1)));
        return list;
    }
}
