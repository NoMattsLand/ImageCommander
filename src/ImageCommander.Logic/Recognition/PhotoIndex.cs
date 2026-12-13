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
    GeoPlace? Place);

public sealed record PhotoQuery(string? PlaceText = null, DateTime? From = null, DateTime? To = null,
    bool OnlyWithLocation = false, int Limit = 5000, long? PersonId = null, bool OldestFirst = false,
    long? AlbumId = null);

public sealed record PhotoHit(
    string RelativePath,
    DateTime Taken,
    DateSource Source,
    double? Latitude,
    double? Longitude,
    string? Place,
    string? City,
    string? Region,
    string? Country);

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
                place_km     REAL
            );
            CREATE INDEX IF NOT EXISTS ix_photos_taken ON photos(taken);
            CREATE INDEX IF NOT EXISTS ix_photos_place ON photos(country, city, place);
            """);
        if (!HasColumn(c, "photos", "crc"))
            Execute(c, "ALTER TABLE photos ADD COLUMN crc TEXT"); // content key for the faces, filled by the face scan
        Execute(c, "CREATE INDEX IF NOT EXISTS ix_photos_content ON photos(crc, size)");
        CreateFaceTables(c);
        if (!HasColumn(c, "persons", "hidden"))
            Execute(c, "ALTER TABLE persons ADD COLUMN hidden INTEGER NOT NULL DEFAULT 0"); // pictures not shown in the app
        CreateAlbumTables(c);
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
                                place, place_ascii, city, region, country_code, country, country_en, place_km)
            VALUES ($path, $size, $modified, $taken, $source, $lat, $lon,
                    $place, $ascii, $city, $region, $cc, $country, $country_en, $km)
            ON CONFLICT(path) DO UPDATE SET
                size = excluded.size, modified = excluded.modified, taken = excluded.taken,
                date_source = excluded.date_source, lat = excluded.lat, lon = excluded.lon,
                place = excluded.place, place_ascii = excluded.place_ascii, city = excluded.city,
                region = excluded.region, country_code = excluded.country_code, country = excluded.country,
                country_en = excluded.country_en, place_km = excluded.place_km,
                crc = CASE WHEN photos.size = excluded.size AND photos.modified = excluded.modified THEN photos.crc END
            """;
        var p = new Dictionary<string, SqliteParameter>();
        foreach (var name in new[] { "$path", "$size", "$modified", "$taken", "$source", "$lat", "$lon",
                     "$place", "$ascii", "$city", "$region", "$cc", "$country", "$country_en", "$km" })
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
        (ulower(place) LIKE $q OR ulower(place_ascii) LIKE $q OR ulower(city) LIKE $q OR ulower(region) LIKE $q
         OR ulower(country) LIKE $q OR ulower(country_en) LIKE $q OR ulower(country_code) = $code
         OR (length($code) >= 3 AND ulower(path) LIKE $q))
        """;

    /// <summary>Finds photos (never those showing a hidden person); returns at most <see cref="PhotoQuery.Limit"/> hits
    /// (newest first, or oldest first) and the total count.</summary>
    public (List<PhotoHit> Hits, int Total) Search(PhotoQuery query)
    {
        var where = new List<string>();
        using var c = Open();
        using var cmd = c.CreateCommand();

        // Each word must match the place, city, region, country (name or code) or, from 3 letters on, the file name
        // (older pictures often carry the place in their name, e.g. 2007-01-19_Laos_Mekong.JPG).
        var words = (query.PlaceText ?? "").Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            where.Add(PlaceMatch.Replace("$q", $"$q{i}").Replace("$code", $"$code{i}"));
            cmd.Parameters.AddWithValue($"$q{i}", "%" + words[i].ToLowerInvariant() + "%");
            cmd.Parameters.AddWithValue($"$code{i}", words[i].ToLowerInvariant());
        }
        if (query.From is { } from)
        {
            where.Add("taken >= $from");
            cmd.Parameters.AddWithValue("$from", from.Date.ToString(TimeFormat, CultureInfo.InvariantCulture));
        }
        if (query.To is { } to)
        {
            where.Add("taken < $to");
            cmd.Parameters.AddWithValue("$to", to.Date.AddDays(1).ToString(TimeFormat, CultureInfo.InvariantCulture));
        }
        if (query.OnlyWithLocation) where.Add("lat IS NOT NULL");
        if (query.PersonId is { } person)
        {
            where.Add("EXISTS (SELECT 1 FROM faces f WHERE f.crc = photos.crc AND f.size = photos.size AND f.person_id = $person)");
            cmd.Parameters.AddWithValue("$person", person);
        }
        if (query.AlbumId is { } album)
        {
            where.Add("EXISTS (SELECT 1 FROM album_photos ap WHERE ap.path = photos.path AND ap.album_id = $album)");
            cmd.Parameters.AddWithValue("$album", album);
        }
        where.Add(NotHidden("photos"));

        var filter = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";
        cmd.CommandText = $"SELECT COUNT(*) FROM photos {filter}";
        int total = Convert.ToInt32(cmd.ExecuteScalar());

        cmd.CommandText = $"""
            SELECT path, taken, date_source, lat, lon, place, city, region, country
            FROM photos {filter} ORDER BY taken {(query.OldestFirst ? "ASC" : "DESC")}, path LIMIT {Math.Max(1, query.Limit)}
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
                    r.IsDBNull(8) ? null : r.GetString(8)));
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
