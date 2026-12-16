using Microsoft.Data.Sqlite;

namespace ImageCommander.Logic.Recognition;

/// <summary><paramref name="Pictures"/>: members that are in the archive and not hidden (what the album shows).</summary>
public sealed record AlbumInfo(long Id, string Name, int Pictures);

/// <summary>A picture of an album; <paramref name="FileName"/> is its name in the album folder (unique per album).</summary>
public sealed record AlbumEntry(string RelativePath, string FileName);

/// <summary>Albums in <c>_photo-index.db</c>: named lists of pictures, kept by archive path (turning a picture keeps
/// its path, so it stays in its albums).</summary>
public sealed partial class PhotoIndex
{
    private static void CreateAlbumTables(SqliteConnection c) => Execute(c, """
        CREATE TABLE IF NOT EXISTS albums (
            id   INTEGER PRIMARY KEY,
            name TEXT NOT NULL UNIQUE COLLATE NOCASE
        );
        CREATE TABLE IF NOT EXISTS album_photos (
            album_id  INTEGER NOT NULL REFERENCES albums(id),
            path      TEXT NOT NULL COLLATE NOCASE,
            file_name TEXT NOT NULL COLLATE NOCASE,
            PRIMARY KEY (album_id, path),
            UNIQUE (album_id, file_name)
        );
        CREATE INDEX IF NOT EXISTS ix_album_photos_path ON album_photos(path);
        """);

    public List<AlbumInfo> Albums()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT a.id, a.name,
                   (SELECT COUNT(*) FROM album_photos ap JOIN photos ON photos.path = ap.path
                    WHERE ap.album_id = a.id AND {NotHidden("photos")})
            FROM albums a ORDER BY a.name COLLATE NOCASE
            """;
        var list = new List<AlbumInfo>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new AlbumInfo(r.GetInt64(0), r.GetString(1), r.GetInt32(2)));
        return list;
    }

    /// <summary>Creates an album, or returns the one that already has this name.</summary>
    public long CreateAlbum(string name)
    {
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("Der Name ist leer.");
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO albums (name) VALUES ($name); SELECT id FROM albums WHERE name = $name";
        cmd.Parameters.AddWithValue("$name", name);
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>False if another album already has the name.</summary>
    public bool RenameAlbum(long albumId, string name)
    {
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("Der Name ist leer.");
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM albums WHERE name = $name AND id <> $id";
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$id", albumId);
        if (Convert.ToInt32(cmd.ExecuteScalar()) > 0) return false;
        cmd.CommandText = "UPDATE albums SET name = $name WHERE id = $id";
        cmd.ExecuteNonQuery();
        return true;
    }

    public void DeleteAlbum(long albumId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM album_photos WHERE album_id = $id; DELETE FROM albums WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", albumId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Adds pictures (archive paths) to an album; pictures already in it are skipped. Each gets a file name
    /// for the album folder: its own, or <c>name (1).jpg</c> if another picture of the album has that name.
    /// Returns how many were added.</summary>
    public int AddToAlbum(long albumId, IEnumerable<string> relativePaths)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var read = c.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT path, file_name FROM album_photos WHERE album_id = $id";
            read.Parameters.AddWithValue("$id", albumId);
            using var r = read.ExecuteReader();
            while (r.Read()) { members.Add(r.GetString(0)); names.Add(r.GetString(1)); }
        }

        using var insert = c.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT INTO album_photos (album_id, path, file_name) VALUES ($id, $path, $name)";
        insert.Parameters.AddWithValue("$id", albumId);
        var path = AddParameter(insert, "$path");
        var name = AddParameter(insert, "$name");
        int added = 0;
        foreach (var p in relativePaths)
        {
            if (!members.Add(p)) continue;
            var fileName = FreeName(Path.GetFileName(p), names);
            names.Add(fileName);
            path.Value = p;
            name.Value = fileName;
            insert.ExecuteNonQuery();
            added++;
        }
        tx.Commit();
        return added;
    }

    private static string FreeName(string fileName, HashSet<string> taken)
    {
        if (!taken.Contains(fileName)) return fileName;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 1; ; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!taken.Contains(candidate)) return candidate;
        }
    }

    public int RemoveFromAlbum(long albumId, IEnumerable<string> relativePaths)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM album_photos WHERE album_id = $id AND path = $path";
        cmd.Parameters.AddWithValue("$id", albumId);
        var path = AddParameter(cmd, "$path");
        int removed = 0;
        foreach (var p in relativePaths)
        {
            path.Value = p;
            removed += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return removed;
    }

    /// <summary>Every picture of the album, also those no longer in the archive or showing a hidden person.</summary>
    public List<AlbumEntry> AlbumEntries(long albumId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path, file_name FROM album_photos WHERE album_id = $id ORDER BY file_name";
        cmd.Parameters.AddWithValue("$id", albumId);
        var list = new List<AlbumEntry>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new AlbumEntry(r.GetString(0), r.GetString(1)));
        return list;
    }
}
