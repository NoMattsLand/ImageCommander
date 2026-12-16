using System.Globalization;
using ImageCommander.Logic.Recognition.Faces;
using Microsoft.Data.Sqlite;

namespace ImageCommander.Logic.Recognition;

public sealed record PictureEntry(string RelativePath, long Size, long ModifiedTicks, string? Crc);

/// <summary>Faces found in one picture content (CRC and size), ready to be stored. <paramref name="Unreadable"/>:
/// the picture could not be decoded; it is stored with -1 faces so it is not tried again.</summary>
public sealed record FaceScan(string Crc, long Size, IReadOnlyList<FaceResult> Faces, bool Unreadable = false);

public sealed record FaceVector(long Id, long? PersonId, bool Confirmed, float[] Embedding);

/// <summary><paramref name="Hidden"/>: pictures showing this person are not shown anywhere in the app.</summary>
/// <param name="Thumbnail">Their best confirmed face (else their best face), for the person list.</param>
public sealed record PersonInfo(long Id, string Name, int Photos, int Faces, int Unconfirmed, bool Hidden = false, byte[]? Thumbnail = null);

public sealed record FaceGroupInfo(long Cluster, int Faces, byte[]? Thumbnail);

/// <summary>A face for the app; <paramref name="X"/>…<paramref name="H"/>: its box in the upright picture (0–1).</summary>
public sealed record FaceItem(long Id, byte[]? Thumbnail, bool Confirmed, float Score, string? RelativePath, DateTime? Taken,
    float X = 0, float Y = 0, float W = 0, float H = 0);

public sealed record FaceStats(int ScannedPictures, int Faces, int WithPerson, int Persons, int Ignored);

/// <summary>Faces and people in <c>_photo-index.db</c>. Faces belong to a picture's content (CRC32 and size),
/// not to its path, so they survive renaming and moving, and copies of a picture share them.</summary>
public sealed partial class PhotoIndex
{
    private static void CreateFaceTables(SqliteConnection c) => Execute(c, """
        CREATE TABLE IF NOT EXISTS face_scans (
            crc   TEXT NOT NULL,
            size  INTEGER NOT NULL,
            faces INTEGER NOT NULL,
            model TEXT NOT NULL,
            PRIMARY KEY (crc, size)
        );
        CREATE TABLE IF NOT EXISTS persons (
            id   INTEGER PRIMARY KEY,
            name TEXT NOT NULL UNIQUE COLLATE NOCASE
        );
        CREATE TABLE IF NOT EXISTS faces (
            id        INTEGER PRIMARY KEY,
            crc       TEXT NOT NULL,
            size      INTEGER NOT NULL,
            x REAL NOT NULL, y REAL NOT NULL, w REAL NOT NULL, h REAL NOT NULL,
            score     REAL NOT NULL,
            embedding BLOB NOT NULL,
            thumb     BLOB,
            person_id INTEGER REFERENCES persons(id),
            confirmed INTEGER NOT NULL DEFAULT 0,
            cluster   INTEGER,
            ignored   INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS ix_faces_content ON faces(crc, size);
        CREATE INDEX IF NOT EXISTS ix_faces_person ON faces(person_id);
        CREATE INDEX IF NOT EXISTS ix_faces_cluster ON faces(cluster);
        -- "this face is not that person": keeps automatic suggestions from coming back
        CREATE TABLE IF NOT EXISTS face_rejections (
            face_id   INTEGER NOT NULL,
            person_id INTEGER NOT NULL,
            PRIMARY KEY (face_id, person_id)
        );
        """);

    private const string InArchive = "EXISTS (SELECT 1 FROM photos ph WHERE ph.crc = f.crc AND ph.size = f.size)";

    /// <summary>SQL condition: the picture content of <paramref name="alias"/> (a row with crc and size) shows no
    /// hidden person. Only confirmed faces count: a picture merely suggested for the person stays visible until checked.</summary>
    internal static string NotHidden(string alias) => $"""
        NOT EXISTS (SELECT 1 FROM faces hf JOIN persons hp ON hp.id = hf.person_id
                    WHERE hp.hidden = 1 AND hf.confirmed = 1 AND hf.crc = {alias}.crc AND hf.size = {alias}.size)
        """;

    // ---- scanning -------------------------------------------------------------------------

    /// <summary>All indexed files with their content key if already known.</summary>
    public List<PictureEntry> Pictures()
    {
        var list = new List<PictureEntry>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path, size, modified, crc FROM photos ORDER BY taken DESC";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new PictureEntry(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetString(3)));
        return list;
    }

    /// <summary>Picture contents already scanned with <paramref name="model"/>.</summary>
    public HashSet<(string Crc, long Size)> ScannedContents(string model)
    {
        var set = new HashSet<(string, long)>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT crc, size FROM face_scans WHERE model = $model";
        cmd.Parameters.AddWithValue("$model", model);
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add((r.GetString(0), r.GetInt64(1)));
        return set;
    }

    public void SetCrcs(IReadOnlyCollection<(string Path, string Crc)> crcs)
    {
        if (crcs.Count == 0) return;
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE photos SET crc = $crc WHERE path = $path";
        var path = AddParameter(cmd, "$path");
        var crc = AddParameter(cmd, "$crc");
        foreach (var (p, value) in crcs)
        {
            path.Value = p;
            crc.Value = value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void SaveFaceScans(IReadOnlyCollection<FaceScan> scans, string model)
    {
        if (scans.Count == 0) return;
        using var c = Open();
        using var tx = c.BeginTransaction();

        using var clear = c.CreateCommand();
        clear.Transaction = tx;
        clear.CommandText = "DELETE FROM faces WHERE crc = $crc AND size = $size AND person_id IS NULL";
        var clearCrc = AddParameter(clear, "$crc");
        var clearSize = AddParameter(clear, "$size");

        using var insert = c.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO faces (crc, size, x, y, w, h, score, embedding, thumb)
            VALUES ($crc, $size, $x, $y, $w, $h, $score, $embedding, $thumb)
            """;
        var p = new Dictionary<string, SqliteParameter>();
        foreach (var name in new[] { "$crc", "$size", "$x", "$y", "$w", "$h", "$score", "$embedding", "$thumb" })
            p[name] = AddParameter(insert, name);

        using var scan = c.CreateCommand();
        scan.Transaction = tx;
        scan.CommandText = "INSERT OR REPLACE INTO face_scans (crc, size, faces, model) VALUES ($crc, $size, $faces, $model)";
        var scanCrc = AddParameter(scan, "$crc");
        var scanSize = AddParameter(scan, "$size");
        var scanFaces = AddParameter(scan, "$faces");
        scan.Parameters.AddWithValue("$model", model);

        foreach (var s in scans)
        {
            clearCrc.Value = s.Crc;
            clearSize.Value = s.Size;
            clear.ExecuteNonQuery(); // leftovers of an older scan; faces already named stay

            foreach (var f in s.Faces)
            {
                p["$crc"].Value = s.Crc;
                p["$size"].Value = s.Size;
                p["$x"].Value = f.X;
                p["$y"].Value = f.Y;
                p["$w"].Value = f.Width;
                p["$h"].Value = f.Height;
                p["$score"].Value = f.Score;
                p["$embedding"].Value = FaceEmbedder.ToBytes(f.Embedding);
                p["$thumb"].Value = f.Thumbnail;
                insert.ExecuteNonQuery();
            }

            scanCrc.Value = s.Crc;
            scanSize.Value = s.Size;
            scanFaces.Value = s.Unreadable ? -1 : s.Faces.Count;
            scan.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// The app rewrote a picture without changing what it shows (e.g. turned it upright, which leaves the upright
    /// view and so the face positions as they were). Its faces, names included, follow it to the new content, and
    /// its index entry gets the new content key, size and file time, so it is not read or scanned again.
    /// If another file still has the old content (a copy), the faces are copied instead of moved.
    /// </summary>
    /// <param name="details">The file's details read again after the rewrite (resolution, orientation, EXIF), or null to keep them.</param>
    public void ContentRewritten(string relativePath, string oldCrc, long oldSize, string newCrc, long newSize, DateTime modifiedUtc,
        PictureDetails? details = null)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        SqliteCommand Command(string sql)
        {
            var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$path", relativePath);
            cmd.Parameters.AddWithValue("$old", oldCrc);
            cmd.Parameters.AddWithValue("$oldSize", oldSize);
            cmd.Parameters.AddWithValue("$new", newCrc);
            cmd.Parameters.AddWithValue("$newSize", newSize);
            cmd.Parameters.AddWithValue("$modified", modifiedUtc.Ticks);
            return cmd;
        }

        // A copy whose content key is not known yet (NULL) may still have the old content: keep the faces for it.
        bool copyExists;
        using (var cmd = Command("""
            SELECT COUNT(*) FROM photos WHERE path <> $path AND size = $oldSize AND (crc = $old OR crc IS NULL)
            """))
            copyExists = Convert.ToInt32(cmd.ExecuteScalar()) > 0;

        if (!copyExists)
        {
            using var move = Command("""
                UPDATE faces SET crc = $new, size = $newSize WHERE crc = $old AND size = $oldSize;
                UPDATE OR REPLACE face_scans SET crc = $new, size = $newSize WHERE crc = $old AND size = $oldSize;
                """);
            move.ExecuteNonQuery();
        }
        else
        {
            var ids = new List<long>();
            using (var select = Command("SELECT id FROM faces WHERE crc = $old AND size = $oldSize"))
            using (var r = select.ExecuteReader())
                while (r.Read()) ids.Add(r.GetInt64(0));

            using var copy = Command("""
                INSERT INTO faces (crc, size, x, y, w, h, score, embedding, thumb, person_id, confirmed, cluster, ignored)
                    SELECT $new, $newSize, x, y, w, h, score, embedding, thumb, person_id, confirmed, cluster, ignored
                    FROM faces WHERE id = $id;
                SELECT last_insert_rowid();
                """);
            var id = AddParameter(copy, "$id");
            using var reject = Command("""
                INSERT INTO face_rejections (face_id, person_id) SELECT $copy, person_id FROM face_rejections WHERE face_id = $id
                """);
            var rejectId = AddParameter(reject, "$id");
            var rejectCopy = AddParameter(reject, "$copy");
            foreach (var f in ids)
            {
                id.Value = f;
                rejectId.Value = f;
                rejectCopy.Value = Convert.ToInt64(copy.ExecuteScalar());
                reject.ExecuteNonQuery();
            }
            using var scan = Command("""
                INSERT OR REPLACE INTO face_scans (crc, size, faces, model)
                    SELECT $new, $newSize, faces, model FROM face_scans WHERE crc = $old AND size = $oldSize
                """);
            scan.ExecuteNonQuery();
        }

        // the rating is of the upright view, which did not change; the old content keeps its rating for copies
        using (var rating = Command("""
            INSERT OR REPLACE INTO quality_scans (crc, size, aesthetic, sharpness, model)
                SELECT $new, $newSize, aesthetic, sharpness, model FROM quality_scans WHERE crc = $old AND size = $oldSize
            """))
            rating.ExecuteNonQuery();

        using (var photo = Command("UPDATE photos SET crc = $new, size = $newSize, modified = $modified WHERE path = $path"))
            photo.ExecuteNonQuery();

        if (details != null)
        {
            // turning a picture changes its stored pixel size and orientation tag (and may change its upright size)
            using var update = Command("""
                UPDATE photos SET width = $width, height = $height, orientation = $orientation, exif = $exif, details = $version
                WHERE path = $path
                """);
            update.Parameters.AddWithValue("$width", (object?)details.Width ?? DBNull.Value);
            update.Parameters.AddWithValue("$height", (object?)details.Height ?? DBNull.Value);
            update.Parameters.AddWithValue("$orientation", details.Orientation);
            update.Parameters.AddWithValue("$exif", (object?)details.Exif ?? DBNull.Value);
            update.Parameters.AddWithValue("$version", 1);
            update.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // ---- grouping -------------------------------------------------------------------------

    /// <summary>Fingerprints of all faces that are not ignored.</summary>
    public List<FaceVector> FaceVectors()
    {
        var list = new List<FaceVector>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, person_id, confirmed, embedding FROM faces WHERE ignored = 0";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new FaceVector(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1), r.GetInt32(2) != 0,
                FaceEmbedder.FromBytes((byte[])r[3])));
        return list;
    }

    public HashSet<(long FaceId, long PersonId)> Rejections()
    {
        var set = new HashSet<(long, long)>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT face_id, person_id FROM face_rejections";
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add((r.GetInt64(0), r.GetInt64(1)));
        return set;
    }

    /// <summary>Gives faces without a person a suggested person (not confirmed); they leave their group.</summary>
    public void SuggestPersons(IReadOnlyCollection<(long FaceId, long PersonId)> suggestions)
    {
        if (suggestions.Count == 0) return;
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE faces SET person_id = $person, confirmed = 0, cluster = NULL WHERE id = $id AND person_id IS NULL";
        var id = AddParameter(cmd, "$id");
        var person = AddParameter(cmd, "$person");
        foreach (var (f, p) in suggestions)
        {
            id.Value = f;
            person.Value = p;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>Replaces the groups of faces without a person.</summary>
    public void SetClusters(IReadOnlyCollection<(long FaceId, int Cluster)> clusters)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var reset = c.CreateCommand();
        reset.Transaction = tx;
        reset.CommandText = "UPDATE faces SET cluster = NULL WHERE cluster IS NOT NULL";
        reset.ExecuteNonQuery();

        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE faces SET cluster = $cluster WHERE id = $id AND person_id IS NULL";
        var id = AddParameter(cmd, "$id");
        var cluster = AddParameter(cmd, "$cluster");
        foreach (var (f, k) in clusters)
        {
            id.Value = f;
            cluster.Value = k;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // ---- reading for the app ----------------------------------------------------------------

    /// <summary>Named people with the number of pictures in the archive showing them. Hidden people and pictures
    /// showing them are left out, unless <paramref name="includeHidden"/> (for the settings, with plain counts).</summary>
    public List<PersonInfo> Persons(bool includeHidden = false)
    {
        var visible = includeHidden ? "" : "AND " + NotHidden("f");
        using var c = Open();
        var faces = new Dictionary<long, (int Faces, int Unconfirmed)>();
        var photos = new Dictionary<long, int>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT person_id, COUNT(*), SUM(confirmed = 0) FROM faces f
                WHERE person_id IS NOT NULL AND ignored = 0 AND {InArchive} {visible} GROUP BY person_id
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read()) faces[r.GetInt64(0)] = (r.GetInt32(1), r.GetInt32(2));
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT f.person_id, COUNT(DISTINCT ph.path) FROM faces f
                JOIN photos ph ON ph.crc = f.crc AND ph.size = f.size
                WHERE f.person_id IS NOT NULL AND f.ignored = 0 {visible} GROUP BY f.person_id
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read()) photos[r.GetInt64(0)] = r.GetInt32(1);
        }
        var thumbs = new Dictionary<long, byte[]>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT person_id, thumb FROM (
                    SELECT f.person_id, f.thumb,
                           ROW_NUMBER() OVER (PARTITION BY f.person_id ORDER BY f.confirmed DESC, f.score DESC, f.id) AS n
                    FROM faces f
                    WHERE f.person_id IS NOT NULL AND f.ignored = 0 AND f.thumb IS NOT NULL AND {InArchive} {visible})
                WHERE n = 1
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read()) thumbs[r.GetInt64(0)] = (byte[])r.GetValue(1);
        }

        var list = new List<PersonInfo>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"SELECT id, name, hidden FROM persons {(includeHidden ? "" : "WHERE hidden = 0")} ORDER BY name COLLATE NOCASE";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long id = r.GetInt64(0);
                var (n, open) = faces.GetValueOrDefault(id);
                list.Add(new PersonInfo(id, r.GetString(1), photos.GetValueOrDefault(id), n, open, r.GetInt32(2) != 0, thumbs.GetValueOrDefault(id)));
            }
        }
        return list;
    }

    /// <summary>Groups of unnamed faces (from pictures without a hidden person), largest first, with the thumbnail of their best face.</summary>
    public List<FaceGroupInfo> FaceGroups(int minFaces = 2, int limit = 500)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT cluster, COUNT(*) AS n,
                   (SELECT thumb FROM faces b WHERE b.cluster = f.cluster AND b.person_id IS NULL AND b.ignored = 0
                    AND {NotHidden("b")} ORDER BY b.score DESC LIMIT 1)
            FROM faces f
            WHERE cluster IS NOT NULL AND person_id IS NULL AND ignored = 0 AND {InArchive} AND {NotHidden("f")}
            GROUP BY cluster HAVING n >= $min ORDER BY n DESC, cluster LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$min", minFaces);
        cmd.Parameters.AddWithValue("$limit", limit);
        var list = new List<FaceGroupInfo>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new FaceGroupInfo(r.GetInt64(0), r.GetInt32(1), r.IsDBNull(2) ? null : (byte[])r[2]));
        return list;
    }

    /// <summary>Faces of a person: suggestions still to check first, then newest first.</summary>
    public List<FaceItem> FacesOfPerson(long personId, int limit = 1000, int offset = 0) =>
        ReadFaces("f.person_id = $key", personId, "f.confirmed, taken DESC, f.id", limit, offset);

    public List<FaceItem> FacesOfGroup(long cluster, int limit = 1000, int offset = 0) =>
        ReadFaces("f.cluster = $key AND f.person_id IS NULL", cluster, "f.score DESC, f.id", limit, offset);

    /// <summary>Groups listed by <see cref="FaceGroups"/> (two faces or more).</summary>
    private static string ListedGroups => $"""
        SELECT g.cluster FROM faces g
        WHERE g.cluster IS NOT NULL AND g.person_id IS NULL AND g.ignored = 0 AND {NotHidden("g")}
              AND EXISTS (SELECT 1 FROM photos ph WHERE ph.crc = g.crc AND ph.size = g.size)
        GROUP BY g.cluster HAVING COUNT(*) >= 2
        """;

    private static string UnknownFilter => $"f.person_id IS NULL AND (f.cluster IS NULL OR f.cluster NOT IN ({ListedGroups}))";

    /// <summary>"Unbekannt": unnamed faces in no listed group (alone, or taken out of a group when it was named), newest first.</summary>
    public List<FaceItem> UnknownFaces(int limit = 1000, int offset = 0) => ReadFaces(UnknownFilter, 0, "taken DESC, f.id", limit, offset);

    public int UnknownFaceCount()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM faces f WHERE {UnknownFilter} AND f.ignored = 0 AND {InArchive} AND {NotHidden("f")}";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private List<FaceItem> ReadFaces(string filter, long key, string order, int limit, int offset = 0)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT f.id, f.thumb, f.confirmed, f.score, ph.path, ph.taken, f.x, f.y, f.w, f.h
            FROM faces f
            JOIN photos ph ON ph.path = (SELECT p2.path FROM photos p2 WHERE p2.crc = f.crc AND p2.size = f.size LIMIT 1)
            WHERE {filter} AND f.ignored = 0 AND {NotHidden("f")}
            ORDER BY {order} LIMIT $limit OFFSET $offset
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
        var list = new List<FaceItem>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new FaceItem(r.GetInt64(0), r.IsDBNull(1) ? null : (byte[])r[1], r.GetInt32(2) != 0, r.GetFloat(3),
                r.GetString(4), DateTime.ParseExact(r.GetString(5), TimeFormat, CultureInfo.InvariantCulture),
                r.GetFloat(6), r.GetFloat(7), r.GetFloat(8), r.GetFloat(9)));
        }
        return list;
    }

    public FaceStats FaceStatistics()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT COUNT(*) FROM face_scans WHERE faces >= 0),
                   (SELECT COUNT(*) FROM faces WHERE ignored = 0),
                   (SELECT COUNT(*) FROM faces WHERE ignored = 0 AND person_id IS NOT NULL),
                   (SELECT COUNT(*) FROM persons),
                   (SELECT COUNT(*) FROM faces WHERE ignored = 1)
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return new FaceStats(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4));
    }

    // ---- changes by the user ----------------------------------------------------------------

    /// <summary>Gives the faces a name; a new name creates the person. Returns the person's id.
    /// <paramref name="notThem"/>: faces of the same group that are someone else; they leave the group (to "Unbekannt")
    /// and are not suggested for this person again.</summary>
    public long NameFaces(IReadOnlyCollection<long> faceIds, string name, IReadOnlyCollection<long>? notThem = null)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        long person = GetOrCreatePerson(c, tx, name);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE faces SET person_id = $person, confirmed = 1, cluster = NULL, ignored = 0 WHERE id = $id;
            DELETE FROM face_rejections WHERE face_id = $id AND person_id = $person;
            """;
        var id = AddParameter(cmd, "$id");
        cmd.Parameters.AddWithValue("$person", person);
        foreach (var f in faceIds)
        {
            id.Value = f;
            cmd.ExecuteNonQuery();
        }

        if (notThem is { Count: > 0 })
        {
            using var other = c.CreateCommand();
            other.Transaction = tx;
            other.CommandText = """
                INSERT OR IGNORE INTO face_rejections (face_id, person_id) VALUES ($id, $person);
                UPDATE faces SET cluster = NULL WHERE id = $id AND person_id IS NULL;
                """;
            var otherId = AddParameter(other, "$id");
            other.Parameters.AddWithValue("$person", person);
            foreach (var f in notThem)
            {
                otherId.Value = f;
                other.ExecuteNonQuery();
            }
        }
        tx.Commit();
        return person;
    }

    /// <summary>Gives the faces to an existing person (drag and drop onto a name). Returns false if the person is gone.</summary>
    public bool AssignFaces(IReadOnlyCollection<long> faceIds, long personId)
    {
        string? name;
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM persons WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", personId);
            name = cmd.ExecuteScalar() as string;
        }
        if (name == null) return false;
        NameFaces(faceIds, name);
        return true;
    }

    /// <summary>Names every face of an unnamed group.</summary>
    public long NameGroup(long cluster, string name)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        long person = GetOrCreatePerson(c, tx, name);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE faces SET person_id = $person, confirmed = 1, cluster = NULL
            WHERE cluster = $cluster AND person_id IS NULL AND ignored = 0
            """;
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$cluster", cluster);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return person;
    }

    private static long GetOrCreatePerson(SqliteConnection c, SqliteTransaction tx, string name)
    {
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("Der Name ist leer.");
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO persons (name) VALUES ($name) ON CONFLICT(name) DO NOTHING; SELECT id FROM persons WHERE name = $name";
        cmd.Parameters.AddWithValue("$name", name);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>Renames a person. If another person already has that name, both become one. Returns the remaining id.</summary>
    public long RenamePerson(long personId, string name)
    {
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("Der Name ist leer.");
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var find = c.CreateCommand();
        find.Transaction = tx;
        find.CommandText = "SELECT id FROM persons WHERE name = $name AND id <> $id";
        find.Parameters.AddWithValue("$name", name);
        find.Parameters.AddWithValue("$id", personId);
        var other = find.ExecuteScalar();

        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", personId);
        if (other is long target)
        {
            // merged into one person: hidden if either was, so no picture shows up by renaming
            cmd.CommandText = """
                UPDATE persons SET hidden = MAX(hidden, (SELECT hidden FROM persons WHERE id = $id)) WHERE id = $target;
                UPDATE faces SET person_id = $target WHERE person_id = $id;
                UPDATE OR IGNORE face_rejections SET person_id = $target WHERE person_id = $id;
                DELETE FROM face_rejections WHERE person_id = $id;
                DELETE FROM persons WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$target", target);
            cmd.ExecuteNonQuery();
            tx.Commit();
            return target;
        }
        cmd.CommandText = "UPDATE persons SET name = $name WHERE id = $id";
        cmd.Parameters.AddWithValue("$name", name);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return personId;
    }

    /// <summary>"Not this person": the faces lose their person and will not be suggested for it again.</summary>
    public void RemoveFromPerson(IReadOnlyCollection<long> faceIds)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO face_rejections (face_id, person_id)
                SELECT id, person_id FROM faces WHERE id = $id AND person_id IS NOT NULL;
            UPDATE faces SET person_id = NULL, confirmed = 0, cluster = NULL WHERE id = $id;
            """;
        var id = AddParameter(cmd, "$id");
        foreach (var f in faceIds)
        {
            id.Value = f;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>Marks suggested faces as checked.</summary>
    public void ConfirmFaces(IReadOnlyCollection<long> faceIds) =>
        UpdateFaces(faceIds, "UPDATE faces SET confirmed = 1 WHERE id = $id AND person_id IS NOT NULL");

    /// <summary>Hides faces of strangers or misdetections from groups and suggestions.</summary>
    public void IgnoreFaces(IReadOnlyCollection<long> faceIds) =>
        UpdateFaces(faceIds, "UPDATE faces SET ignored = 1, person_id = NULL, confirmed = 0, cluster = NULL WHERE id = $id");

    public void IgnoreGroup(long cluster)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE faces SET ignored = 1, cluster = NULL WHERE cluster = $cluster AND person_id IS NULL";
        cmd.Parameters.AddWithValue("$cluster", cluster);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Hides or shows again every picture showing the person.</summary>
    public void SetPersonHidden(long personId, bool hidden)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE persons SET hidden = $hidden WHERE id = $id";
        cmd.Parameters.AddWithValue("$hidden", hidden ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", personId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Archive paths of the pictures showing a hidden person.</summary>
    public HashSet<string> HiddenPaths()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT path FROM photos WHERE crc IS NOT NULL AND NOT ({NotHidden("photos")})";
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    /// <summary>Deletes the name; its faces become unnamed again.</summary>
    public void DeletePerson(long personId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE faces SET person_id = NULL, confirmed = 0, cluster = NULL WHERE person_id = $id;
            DELETE FROM face_rejections WHERE person_id = $id;
            DELETE FROM persons WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", personId);
        cmd.ExecuteNonQuery();
    }

    private void UpdateFaces(IReadOnlyCollection<long> faceIds, string sql)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        var id = AddParameter(cmd, "$id");
        foreach (var f in faceIds)
        {
            id.Value = f;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
