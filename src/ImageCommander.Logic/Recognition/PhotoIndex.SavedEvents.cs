using System.Globalization;
using Microsoft.Data.Sqlite;
using ImageCommander.Logic.Recognition.Events;

namespace ImageCommander.Logic.Recognition;

/// <summary>An event the user saved: it became the album <see cref="AlbumId"/>.</summary>
public sealed record SavedEvent(long Id, EventKind Kind, DateTime Start, DateTime End, long AlbumId, string AlbumName);

/// <summary>Saved events (Ereignisse → Speichern): the link from an event to the album that holds its pictures, so a
/// later search shows the event as saved, under its (possibly renamed) album name.</summary>
public sealed partial class PhotoIndex
{
    private static void CreateSavedEventTable(SqliteConnection c) => Execute(c, """
        CREATE TABLE IF NOT EXISTS saved_events (
            id       INTEGER PRIMARY KEY,
            kind     INTEGER NOT NULL,
            start    TEXT NOT NULL,
            end      TEXT NOT NULL,
            album_id INTEGER NOT NULL
        );
        """);

    /// <summary>Saved events whose album still exists.</summary>
    public List<SavedEvent> SavedEvents()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT e.id, e.kind, e.start, e.end, a.id, a.name FROM saved_events e JOIN albums a ON a.id = e.album_id";
        var list = new List<SavedEvent>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new SavedEvent(r.GetInt64(0), (EventKind)r.GetInt32(1),
                DateTime.ParseExact(r.GetString(2), TimeFormat, CultureInfo.InvariantCulture),
                DateTime.ParseExact(r.GetString(3), TimeFormat, CultureInfo.InvariantCulture), r.GetInt64(4), r.GetString(5)));
        return list;
    }

    public long SaveEvent(PhotoEvent e, long albumId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO saved_events (kind, start, end, album_id) VALUES ($k, $s, $e, $a); SELECT last_insert_rowid()";
        cmd.Parameters.AddWithValue("$k", (int)e.Kind);
        cmd.Parameters.AddWithValue("$s", e.Start.ToString(TimeFormat, CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$e", e.End.ToString(TimeFormat, CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$a", albumId);
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>The saved event this found event is (same kind, overlapping time), if any. Events found again
    /// after new pictures arrived may have grown a little; the overlap still finds them.</summary>
    public static SavedEvent? Match(PhotoEvent e, IEnumerable<SavedEvent> saved) =>
        saved.Where(s => s.Kind == e.Kind && s.Start <= e.End && e.Start <= s.End)
             .MaxBy(s => (Min(s.End, e.End) - Max(s.Start, e.Start)).Ticks);

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
