using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ImageCommander.Logic.Recognition;

public sealed record PhotoRecord(
    string RelativePath,
    long Size,
    DateTime ModifiedUtc,
    DateTime Taken,
    DateSource Source,
    double? Latitude,
    double? Longitude,
    GeoPlace? Place,
    PictureDetails? Details = null);

public sealed record PhotoQuery(string? PlaceText = null, DateTime? From = null, DateTime? To = null,
    bool OnlyWithLocation = false, int Limit = 5000, long? PersonId = null, bool OldestFirst = false,
    long? AlbumId = null, string? Place = null, string? Country = null, bool WithPeople = false,
    QualityLevel Quality = QualityLevel.All, bool BestFirst = false, int MinStars = 0,
    ContentFilter? Content = null, GeoArea? Area = null, DateTime? OnThisDay = null, long? SecondPersonId = null);

public sealed record PhotoHit(
    string RelativePath,
    DateTime Taken,
    DateSource Source,
    double? Latitude,
    double? Longitude,
    string? Place,
    string? City,
    string? Region,
    string? Country,
    float? Aesthetic = null,
    float? Sharpness = null,
    PictureDetails? Details = null,
    float? Match = null);

public sealed record PlaceCount(string Place, string? Country, int Count);

public sealed record YearCount(int Year, int Count);

public sealed record IndexStats(int Photos, int WithLocation, int WithPlace, int FromExif, int FromFileName, int FromFileDate);

/// <summary>
/// SQLite database <c>_photo-index.db</c> in the archive root with capture time and place of every picture.
/// Each call opens its own (pooled) connection, so it can be used from several threads.
/// </summary>
public sealed partial class PhotoIndex
{
    public const string FileName = "_photo-index.db";
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";

    private readonly string _connectionString;

    public string DatabasePath { get; }

    public PhotoIndex(string databasePath)
    {
        DatabasePath = databasePath;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = true }.ToString();
        using var c = Open();
        Execute(c, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS photos (
                path         TEXT PRIMARY KEY COLLATE NOCASE,
                size         INTEGER NOT NULL,
                modified     INTEGER NOT NULL,
                taken        TEXT NOT NULL,
                date_source  INTEGER NOT NULL,
                lat          REAL,
                lon          REAL,
                place        TEXT,
                place_ascii  TEXT,
                city         TEXT,
                region       TEXT,
                country_code TEXT,
                country      TEXT,
                country_en   TEXT,
                place_km     REAL,
                width        INTEGER,
                height       INTEGER,
                camera       TEXT,
                lens         TEXT,
                exposure     TEXT,
                duration     REAL,
                orientation  INTEGER,
                exif         TEXT,
                details      INTEGER
            );
            CREATE INDEX IF NOT EXISTS ix_photos_taken ON photos(taken);
            CREATE INDEX IF NOT EXISTS ix_photos_place ON photos(country, city, place);
            """);
        AddColumn(c, "photos", "crc", "TEXT"); // content key for the faces, filled by the face scan
        Execute(c, "CREATE INDEX IF NOT EXISTS ix_photos_content ON photos(crc, size)");
        CreateFaceTables(c);
        AddColumn(c, "persons", "hidden", "INTEGER NOT NULL DEFAULT 0"); // pictures not shown in the app
        CreateAlbumTables(c);
        CreateQualityTables(c);
        AddSimilarityColumns(c);
        CreateSavedSearchTable(c);
        AddProfileColumns(c);
        CreateSavedEventTable(c);
    }

    /// <summary>Adds a column to an older index. The app opens the index from several places at once (and maybe from
    /// a second window), so another connection may have added it in between: that is fine.</summary>
    private static void AddColumn(SqliteConnection c, string table, string column, string type)
    {
        if (HasColumn(c, table, column)) return;
        try
        {
            Execute(c, $"ALTER TABLE {table} ADD COLUMN {column} {type}");
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
            // added by another connection meanwhile
        }
    }

    private static bool HasColumn(SqliteConnection c, string table, string column)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $name";
        cmd.Parameters.AddWithValue("$name", column);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    public static PhotoIndex ForArchive(string root) => new(Path.Combine(root, FileName));

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        // Case-insensitive matching that also works for umlauts (SQLite's LIKE only folds ASCII).
        c.CreateFunction("ulower", (string? s) => s?.ToLowerInvariant());
        return c;
    }

    private static void Execute(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Size and modification time of every indexed file, to find unchanged files quickly.</summary>
    public Dictionary<string, (long Size, long ModifiedTicks)> LoadStamps()
    {
        var result = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path, size, modified FROM photos";
        using var r = cmd.ExecuteReader();
        while (r.Read()) result[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2));
        return result;
    }

    public void Upsert(IReadOnlyCollection<PhotoRecord> records)
    {
        if (records.Count == 0) return;
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO photos (path, size, modified, taken, date_source, lat, lon,
                                place, place_ascii, city, region, country_code, country, country_en, place_km,
                                width, height, camera, lens, exposure, duration, details, orientation, exif)
            VALUES ($path, $size, $modified, $taken, $source, $lat, $lon,
                    $place, $ascii, $city, $region, $cc, $country, $country_en, $km,
                    $width, $height, $camera, $lens, $exposure, $duration, $details, $orientation, $exif)
            ON CONFLICT(path) DO UPDATE SET
                size = excluded.size, modified = excluded.modified, taken = excluded.taken,
                date_source = excluded.date_source, lat = excluded.lat, lon = excluded.lon,
                place = excluded.place, place_ascii = excluded.place_ascii, city = excluded.city,
                region = excluded.region, country_code = excluded.country_code, country = excluded.country,
                country_en = excluded.country_en, place_km = excluded.place_km,
                width = excluded.width, height = excluded.height, camera = excluded.camera, lens = excluded.lens,
                exposure = excluded.exposure, duration = excluded.duration, details = excluded.details,
                orientation = excluded.orientation, exif = excluded.exif,
                crc = CASE WHEN photos.size = excluded.size AND photos.modified = excluded.modified THEN photos.crc END
            """;
        var p = new Dictionary<string, SqliteParameter>();
        foreach (var name in new[] { "$path", "$size", "$modified", "$taken", "$source", "$lat", "$lon",
                     "$place", "$ascii", "$city", "$region", "$cc", "$country", "$country_en", "$km",
                     "$width", "$height", "$camera", "$lens", "$exposure", "$duration", "$details", "$orientation", "$exif" })
            p[name] = AddParameter(cmd, name);

        foreach (var rec in records)
        {
            p["$path"].Value = rec.RelativePath;
            p["$size"].Value = rec.Size;
            p["$modified"].Value = rec.ModifiedUtc.Ticks;
            p["$taken"].Value = rec.Taken.ToString(TimeFormat, CultureInfo.InvariantCulture);
            p["$source"].Value = (int)rec.Source;
            p["$lat"].Value = (object?)rec.Latitude ?? DBNull.Value;
            p["$lon"].Value = (object?)rec.Longitude ?? DBNull.Value;
            SetPlace(p, rec.Place);
            var d = rec.Details;
            p["$width"].Value = (object?)d?.Width ?? DBNull.Value;
            p["$height"].Value = (object?)d?.Height ?? DBNull.Value;
            p["$camera"].Value = (object?)d?.Camera ?? DBNull.Value;
            p["$lens"].Value = (object?)d?.Lens ?? DBNull.Value;
            p["$exposure"].Value = (object?)d?.Exposure ?? DBNull.Value;
            p["$duration"].Value = (object?)d?.Duration?.TotalSeconds ?? DBNull.Value;
            p["$details"].Value = d != null ? 1 : DBNull.Value;
            p["$orientation"].Value = (object?)d?.Orientation ?? DBNull.Value;
            p["$exif"].Value = (object?)d?.Exif ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>Untyped parameter: the type follows the value (text, integer, real or null).</summary>
    private static SqliteParameter AddParameter(SqliteCommand cmd, string name)
    {
        var prm = cmd.CreateParameter();
        prm.ParameterName = name;
        cmd.Parameters.Add(prm);
        return prm;
    }

    private static void SetPlace(Dictionary<string, SqliteParameter> p, GeoPlace? g)
    {
        p["$place"].Value = (object?)g?.Place ?? DBNull.Value;
        p["$ascii"].Value = (object?)g?.PlaceAscii ?? DBNull.Value;
        p["$city"].Value = (object?)g?.City ?? DBNull.Value;
        p["$region"].Value = (object?)g?.Region ?? DBNull.Value;
        p["$cc"].Value = (object?)g?.CountryCode ?? DBNull.Value;
        p["$country"].Value = (object?)g?.Country ?? DBNull.Value;
        p["$country_en"].Value = (object?)g?.CountryEnglish ?? DBNull.Value;
        p["$km"].Value = (object?)g?.DistanceKm ?? DBNull.Value;
    }

    /// <summary>Photos with GPS position but no place name yet (e.g. indexed before the place data was loaded).</summary>
    public List<(string Path, double Lat, double Lon)> WithoutPlace()
    {
        var list = new List<(string, double, double)>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path, lat, lon FROM photos WHERE lat IS NOT NULL AND place IS NULL";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(0), r.GetDouble(1), r.GetDouble(2)));
        return list;
    }

    public void SetPlaces(IReadOnlyCollection<(string Path, GeoPlace? Place)> places)
    {
        if (places.Count == 0) return;
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE photos SET place = $place, place_ascii = $ascii, city = $city, region = $region,
                country_code = $cc, country = $country, country_en = $country_en, place_km = $km
            WHERE path = $path
            """;
        var p = new Dictionary<string, SqliteParameter>();
        foreach (var name in new[] { "$path", "$place", "$ascii", "$city", "$region", "$cc", "$country", "$country_en", "$km" })
            p[name] = AddParameter(cmd, name);
        foreach (var (path, place) in places)
        {
            p["$path"].Value = path;
            SetPlace(p, place);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public int RemoveAllExcept(IReadOnlySet<string> existing)
    {
        var gone = LoadStamps().Keys.Where(k => !existing.Contains(k)).ToList();
        if (gone.Count == 0) return 0;
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM photos WHERE path = $path";
        var p = cmd.Parameters.Add("$path", SqliteType.Text);
        foreach (var path in gone) { p.Value = path; cmd.ExecuteNonQuery(); }
        tx.Commit();
        return gone.Count;
    }

    private const string PlaceMatch = """
        (ulower(photos.place) LIKE $q OR ulower(photos.place_ascii) LIKE $q OR ulower(photos.city) LIKE $q
         OR ulower(photos.region) LIKE $q OR ulower(photos.country) LIKE $q OR ulower(photos.country_en) LIKE $q
         OR ulower(photos.country_code) = $code OR (length($code) >= 3 AND ulower(photos.path) LIKE $q))
        """;

    /// <summary>Filters of a <see cref="PhotoQuery"/> that a facet list leaves out (its own, and the ones it excludes).</summary>
    [Flags]
    private enum Skip { None = 0, Text = 1, Dates = 2, Person = 4, Album = 8, Place = 16 }

    /// <summary>The conditions of the query as one SQL expression on <c>photos</c>; adds the parameters to <paramref name="cmd"/>.</summary>
    private static string Condition(PhotoQuery query, SqliteCommand cmd, Skip skip = Skip.None)
    {
        var where = new List<string>();

        // Each word must match the place, city, region, country (name or code) or, from 3 letters on, the file name
        // (older pictures often carry the place in their name, e.g. 2007-01-19_Laos_Mekong.JPG).
        var words = skip.HasFlag(Skip.Text) ? [] : (query.PlaceText ?? "").Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            where.Add(PlaceMatch.Replace("$q", $"$q{i}").Replace("$code", $"$code{i}"));
            cmd.Parameters.AddWithValue($"$q{i}", "%" + words[i].ToLowerInvariant() + "%");
            cmd.Parameters.AddWithValue($"$code{i}", words[i].ToLowerInvariant());
        }
        if (!skip.HasFlag(Skip.Dates) && query.From is { } from)
        {
            where.Add("photos.taken >= $from");
            cmd.Parameters.AddWithValue("$from", from.Date.ToString(TimeFormat, CultureInfo.InvariantCulture));
        }
        if (!skip.HasFlag(Skip.Dates) && query.To is { } to)
        {
            where.Add("photos.taken < $to");
            cmd.Parameters.AddWithValue("$to", to.Date.AddDays(1).ToString(TimeFormat, CultureInfo.InvariantCulture));
        }
        if (!skip.HasFlag(Skip.Place) && query.Place is { } place)
        {
            where.Add("COALESCE(photos.city, photos.place) = $placeName AND photos.country IS $placeCountry");
            cmd.Parameters.AddWithValue("$placeName", place);
            cmd.Parameters.AddWithValue("$placeCountry", (object?)query.Country ?? DBNull.Value);
        }
        if (query.OnlyWithLocation) where.Add("photos.lat IS NOT NULL");
        if (!skip.HasFlag(Skip.Person) && query.PersonId is { } person)
        {
            // Not a correlated EXISTS: SQLite then walks all faces of the person for every picture (via ix_faces_person),
            // which took a minute with a year and a person on 40,000 pictures. This list is built once.
            where.Add("(photos.crc, photos.size) IN (SELECT pf.crc, pf.size FROM faces pf WHERE pf.person_id = $person)");
            cmd.Parameters.AddWithValue("$person", person);
        }
        if (!skip.HasFlag(Skip.Person) && query.WithPeople) where.Add(WithPeopleCondition);
        if (!skip.HasFlag(Skip.Album) && query.AlbumId is { } album)
        {
            where.Add("EXISTS (SELECT 1 FROM album_photos fap WHERE fap.path = photos.path AND fap.album_id = $album)");
            cmd.Parameters.AddWithValue("$album", album);
        }
        if (query.Quality != QualityLevel.All) where.Add(QualityCondition(query.Quality, cmd));
        if (query.MinStars > 0) where.Add(StarsCondition(query.MinStars, cmd));
        ExtraConditions(query, cmd, where, skip);
        where.Add(NotHidden("photos"));
        return string.Join(" AND ", where);
    }

    /// <summary>The picture shows at least one face (named or not) that was not set aside as "kein Gesicht".</summary>
    private const string WithPeopleCondition =
        "(photos.crc, photos.size) IN (SELECT wf.crc, wf.size FROM faces wf WHERE wf.ignored = 0)";

    /// <summary>Finds photos (never those showing a hidden person); returns at most <see cref="PhotoQuery.Limit"/> hits
    /// (newest first, or oldest first) and the total count.</summary>
    public (List<PhotoHit> Hits, int Total) Search(PhotoQuery query)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        var filter = "WHERE " + Condition(query, cmd);
        cmd.CommandText = $"SELECT COUNT(*) FROM photos {filter}";
        int total = Convert.ToInt32(cmd.ExecuteScalar());

        var order = $"taken {(query.OldestFirst ? "ASC" : "DESC")}, path";
        if (query.BestFirst) order = $"{QualityOrder(cmd)}, {order}";
        // a content search lists the best matches first
        var match = query.Content != null ? $"{ContentFunction}(sq.embedding)" : "NULL";
        if (query.Content != null) order = $"{match} DESC, {order}";
        cmd.CommandText = $"""
            SELECT path, taken, date_source, lat, lon, place, city, region, country, sq.aesthetic, sq.sharpness,
                   photos.size, width, height, camera, lens, exposure, duration, details, orientation, exif, {match}
            FROM photos LEFT JOIN quality_scans sq ON sq.crc = photos.crc AND sq.size = photos.size
            {filter} ORDER BY {order} LIMIT {Math.Max(1, query.Limit)}
            """;
        var hits = new List<PhotoHit>();
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                hits.Add(new PhotoHit(
                    r.GetString(0),
                    DateTime.ParseExact(r.GetString(1), TimeFormat, CultureInfo.InvariantCulture),
                    (DateSource)r.GetInt32(2),
                    r.IsDBNull(3) ? null : r.GetDouble(3),
                    r.IsDBNull(4) ? null : r.GetDouble(4),
                    r.IsDBNull(5) ? null : r.GetString(5),
                    r.IsDBNull(6) ? null : r.GetString(6),
                    r.IsDBNull(7) ? null : r.GetString(7),
                    r.IsDBNull(8) ? null : r.GetString(8),
                    r.IsDBNull(9) ? null : r.GetFloat(9),
                    r.IsDBNull(10) ? null : r.GetFloat(10),
                    r.IsDBNull(18) ? null : new PictureDetails(
                        r.IsDBNull(12) ? null : r.GetInt32(12),
                        r.IsDBNull(13) ? null : r.GetInt32(13),
                        r.GetInt64(11),
                        r.IsDBNull(14) ? null : r.GetString(14),
                        r.IsDBNull(15) ? null : r.GetString(15),
                        r.IsDBNull(16) ? null : r.GetString(16),
                        r.IsDBNull(17) ? null : TimeSpan.FromSeconds(r.GetDouble(17)),
                        r.IsDBNull(19) ? 1 : r.GetInt32(19),
                        r.IsDBNull(20) ? null : r.GetString(20)),
                    r.IsDBNull(21) ? null : r.GetFloat(21)));
            }
        }
        return (hits, total);
    }

    /// <summary>Most photographed places (city if known, else the place itself).</summary>
    public List<PlaceCount> Places(int limit = 500)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT COALESCE(city, place) AS p, country, COUNT(*) AS n FROM photos
            WHERE place IS NOT NULL AND {NotHidden("photos")} GROUP BY p, country ORDER BY n DESC LIMIT {limit}
            """;
        var list = new List<PlaceCount>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new PlaceCount(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt32(2)));
        return list;
    }

    public List<YearCount> Years()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT CAST(substr(taken, 1, 4) AS INTEGER) AS y, COUNT(*) FROM photos
            WHERE {NotHidden("photos")} GROUP BY y ORDER BY y DESC
            """;
        var list = new List<YearCount>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new YearCount(r.GetInt32(0), r.GetInt32(1)));
        return list;
    }

    public IndexStats Stats()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(lat IS NOT NULL), 0), COALESCE(SUM(place IS NOT NULL), 0),
                   COALESCE(SUM(date_source = 0), 0), COALESCE(SUM(date_source = 1), 0), COALESCE(SUM(date_source = 2), 0)
            FROM photos
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return new IndexStats(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5));
    }
}
