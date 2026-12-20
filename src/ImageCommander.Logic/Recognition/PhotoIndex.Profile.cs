using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ImageCommander.Logic.Recognition;

/// <summary>Another person seen on pictures together with a person, and on how many.</summary>
public sealed record Companion(long PersonId, string Name, int Pictures);

/// <summary>A person's face of one year: the clearest one (confirmed faces first), for the timeline.</summary>
public sealed record TimelineFace(int Year, byte[]? Thumbnail, DateTime Taken, string RelativePath, int Pictures);

/// <summary>A named person on a picture, with their birthday if known (for the age at the time).</summary>
public sealed record PersonOnPicture(long PersonId, string Name, DateOnly? Birthday);

/// <summary>Birthdays, "often together with", the timeline of a person, and who is on a picture.</summary>
public sealed partial class PhotoIndex
{
    private static void AddProfileColumns(SqliteConnection c) => AddColumn(c, "persons", "birthday", "TEXT");

    public DateOnly? Birthday(long personId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT birthday FROM persons WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", personId);
        return ParseDay(cmd.ExecuteScalar());
    }

    public void SetBirthday(long personId, DateOnly? birthday)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE persons SET birthday = $b WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", personId);
        cmd.Parameters.AddWithValue("$b", birthday is { } b ? b.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static DateOnly? ParseDay(object? value) =>
        value is string s && DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>The people most often on the same pictures as <paramref name="personId"/> (hidden people left out).</summary>
    public List<Companion> Companions(long personId, int limit = 12)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT f2.person_id, p.name, COUNT(DISTINCT ph.path) AS n
            FROM faces f1
            JOIN faces f2 ON f2.crc = f1.crc AND f2.size = f1.size AND f2.person_id IS NOT NULL AND f2.person_id <> f1.person_id AND f2.ignored = 0
            JOIN persons p ON p.id = f2.person_id AND p.hidden = 0
            JOIN photos ph ON ph.crc = f1.crc AND ph.size = f1.size
            WHERE f1.person_id = $id AND f1.ignored = 0 AND {NotHidden("ph")}
            GROUP BY f2.person_id, p.name ORDER BY n DESC LIMIT {Math.Max(1, limit)}
            """;
        cmd.Parameters.AddWithValue("$id", personId);
        var list = new List<Companion>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new Companion(r.GetInt64(0), r.GetString(1), r.GetInt32(2)));
        return list;
    }

    /// <summary>One face per year in which the person was photographed: confirmed before suggested, then the face the
    /// detector was surest about. Pictures dated only by the file date are left out.</summary>
    public List<TimelineFace> Timeline(long personId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT CAST(substr(ph.taken, 1, 4) AS INTEGER), f.thumb, ph.taken, ph.path, f.confirmed, f.score, f.w * f.h
            FROM faces f JOIN photos ph ON ph.crc = f.crc AND ph.size = f.size
            WHERE f.person_id = $id AND f.ignored = 0 AND ph.date_source <> 2 AND {NotHidden("ph")}
            """;
        cmd.Parameters.AddWithValue("$id", personId);
        var rows = new List<(int Year, byte[]? Thumb, DateTime Taken, string Path, bool Confirmed, double Score, double Area)>();
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                rows.Add((r.GetInt32(0), r.IsDBNull(1) ? null : (byte[])r[1],
                    DateTime.ParseExact(r.GetString(2), TimeFormat, CultureInfo.InvariantCulture), r.GetString(3),
                    r.GetInt64(4) != 0, r.GetDouble(5), r.IsDBNull(6) ? 0 : r.GetDouble(6)));
        }
        return rows.GroupBy(x => x.Year).OrderBy(g => g.Key).Select(g =>
        {
            // bigger faces look better in the small thumbnail; the detector's score breaks ties
            var best = g.OrderByDescending(x => x.Confirmed).ThenByDescending(x => x.Score * Math.Sqrt(x.Area)).First();
            return new TimelineFace(g.Key, best.Thumb, best.Taken, best.Path, g.Select(x => x.Path).Distinct().Count());
        }).ToList();
    }

    /// <summary>Named people on this file (confirmed or suggested), left to right.</summary>
    public List<PersonOnPicture> PersonsOn(string relativePath)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, p.name, p.birthday, MIN(f.x) FROM photos ph
            JOIN faces f ON f.crc = ph.crc AND f.size = ph.size AND f.ignored = 0
            JOIN persons p ON p.id = f.person_id
            WHERE ph.path = $path GROUP BY p.id, p.name, p.birthday ORDER BY MIN(f.x)
            """;
        cmd.Parameters.AddWithValue("$path", relativePath);
        var list = new List<PersonOnPicture>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new PersonOnPicture(r.GetInt64(0), r.GetString(1), ParseDay(r.IsDBNull(2) ? null : r.GetString(2))));
        return list;
    }

    /// <summary>Age in whole years on <paramref name="day"/>; null before the birth.</summary>
    public static int? AgeOn(DateOnly birthday, DateTime day)
    {
        int age = day.Year - birthday.Year;
        if (day.Month < birthday.Month || day.Month == birthday.Month && day.Day < birthday.Day) age--;
        return age < 0 ? null : age;
    }
}
