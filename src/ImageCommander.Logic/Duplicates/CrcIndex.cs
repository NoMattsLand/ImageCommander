using ImageCommander.Logic.Infrastructure;
using System.Globalization;
using System.IO.Hashing;
using ImageCommander.Logic.Recognition;
using Microsoft.Data.Sqlite;

namespace ImageCommander.Logic.Duplicates;

/// <summary>CRC of one archive file. Size and modification time tell whether the stored CRC is still valid.</summary>
public sealed class CrcEntry
{
    public long Size { get; set; }
    public DateTime ModifiedUtc { get; set; }
    public string Crc { get; set; } = "";

    /// <summary>CRC and size the file had before the app rewrote it (e.g. turned upright). The phone still has
    /// the file with this content, so sync must treat it as already in the archive.</summary>
    public string? OriginalCrc { get; set; }
    public long? OriginalSize { get; set; }
}

/// <summary>Files with the same content. Kept even after you delete some of them, so sync knows
/// that those names are already in the archive under another name.</summary>
public sealed class DuplicateGroup
{
    public string Crc { get; set; } = "";
    public long Size { get; set; }
    /// <summary>Paths relative to the archive root, e.g. <c>Photos\2025\20250101_120000.jpg</c>.</summary>
    public List<string> Files { get; set; } = new();
    public DateTime FirstFound { get; set; }
}

/// <summary>
/// The CRC32 of every picture (so it is computed only once) and the duplicate groups found so far, stored in the
/// tables <c>crc_files</c>, <c>duplicate_groups</c> and <c>duplicate_files</c> of <c>_photo-index.db</c>.
/// Everything is kept in memory; <see cref="Save"/> writes only what changed since the last save.
/// One shared instance per archive folder, safe to use from several threads.
/// </summary>
public sealed class CrcIndex
{
    private static readonly Dictionary<string, CrcIndex> Instances = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _gate = new();
    private readonly object _saveGate = new();
    private readonly string _connectionString;
    private readonly Dictionary<string, CrcEntry> _files;
    private readonly List<DuplicateGroup> _groups;
    private readonly HashSet<string> _dirtyFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string Crc, long Size)> _dirtyGroups = new();
    private Dictionary<(string Crc, long Size), List<string>>? _byContent;

    public string Root { get; }
    public string DatabasePath => Path.Combine(Root, PhotoIndex.FileName);

    private CrcIndex(string root)
    {
        Root = root;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString();
        if (File.Exists(DatabasePath))
        {
            using var c = Open();
            (_files, _groups) = Load(c);
            RemoveOutsideYearFolders(c);
        }
        else
        {
            // new archive: the database is created with the first save
            _files = new(StringComparer.OrdinalIgnoreCase);
            _groups = new();
        }
    }

    private const string Schema = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS crc_files (
                path          TEXT PRIMARY KEY COLLATE NOCASE,
                size          INTEGER NOT NULL,
                modified      INTEGER NOT NULL,
                crc           TEXT NOT NULL,
                original_crc  TEXT,
                original_size INTEGER
            );
            CREATE TABLE IF NOT EXISTS duplicate_groups (
                id          INTEGER PRIMARY KEY,
                crc         TEXT NOT NULL,
                size        INTEGER NOT NULL,
                first_found TEXT NOT NULL,
                UNIQUE (crc, size)
            );
            CREATE TABLE IF NOT EXISTS duplicate_files (
                group_id INTEGER NOT NULL REFERENCES duplicate_groups(id) ON DELETE CASCADE,
                path     TEXT NOT NULL COLLATE NOCASE,
                PRIMARY KEY (group_id, path)
            );
            """;

    /// <summary>The shared index of an archive folder, loaded from the database the first time.</summary>
    public static CrcIndex For(string root)
    {
        root = Path.GetFullPath(root).TrimEnd('\\');
        lock (Instances)
        {
            if (!Instances.TryGetValue(root, out var index))
                Instances[root] = index = new CrcIndex(root);
            return index;
        }
    }

    /// <summary>Loads without sharing, for tests.</summary>
    public static CrcIndex LoadUnshared(string root) => new(Path.GetFullPath(root).TrimEnd('\\'));

    /// <summary>Opens the database and creates the tables if they are missing.</summary>
    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        Execute(c, Schema);
        Execute(c, "PRAGMA foreign_keys = ON");
        return c;
    }

    private static void Execute(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static (Dictionary<string, CrcEntry>, List<DuplicateGroup>) Load(SqliteConnection c)
    {
        var files = new Dictionary<string, CrcEntry>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT path, size, modified, crc, original_crc, original_size FROM crc_files";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                files[r.GetString(0)] = new CrcEntry
                {
                    Size = r.GetInt64(1),
                    ModifiedUtc = new DateTime(r.GetInt64(2), DateTimeKind.Utc),
                    Crc = r.GetString(3),
                    OriginalCrc = r.IsDBNull(4) ? null : r.GetString(4),
                    OriginalSize = r.IsDBNull(5) ? null : r.GetInt64(5),
                };
        }

        var groups = new Dictionary<long, DuplicateGroup>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, crc, size, first_found FROM duplicate_groups ORDER BY id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                groups[r.GetInt64(0)] = new DuplicateGroup
                {
                    Crc = r.GetString(1),
                    Size = r.GetInt64(2),
                    FirstFound = DateTime.Parse(r.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                };
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT group_id, path FROM duplicate_files";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (groups.TryGetValue(r.GetInt64(0), out var g)) g.Files.Add(r.GetString(1));
        }
        foreach (var g in groups.Values) g.Files.Sort(StringComparer.OrdinalIgnoreCase);
        return (files, groups.Values.ToList());
    }

    /// <summary>Only the year folders count: entries of other folders (album folders, photo book exports; written by
    /// older versions that scanned the whole archive) are removed, from memory and from the database. A group left
    /// with fewer than two names is removed too.</summary>
    private void RemoveOutsideYearFolders(SqliteConnection c)
    {
        var staleFiles = _files.Keys.Where(p => !ArchiveLayout.IsInYearFolder(p)).ToList();
        var staleNames = _groups.SelectMany(g => g.Files).Where(p => !ArchiveLayout.IsInYearFolder(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (staleFiles.Count == 0 && staleNames.Count == 0) return;
        foreach (var p in staleFiles) _files.Remove(p);
        foreach (var g in _groups) g.Files.RemoveAll(p => !ArchiveLayout.IsInYearFolder(p));
        _groups.RemoveAll(g => g.Files.Count < 2); // one name left is no duplicate
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM crc_files WHERE path = $p; DELETE FROM duplicate_files WHERE path = $p";
            var p = cmd.Parameters.Add("$p", SqliteType.Text);
            foreach (var path in staleFiles.Concat(staleNames))
            {
                p.Value = path;
                cmd.ExecuteNonQuery();
            }
        }
        Execute(c, "DELETE FROM duplicate_files WHERE group_id IN (SELECT group_id FROM duplicate_files GROUP BY group_id HAVING COUNT(*) < 2)", tx);
        Execute(c, "DELETE FROM duplicate_groups WHERE id NOT IN (SELECT group_id FROM duplicate_files)", tx);
        tx.Commit();
    }

    public int Count { get { lock (_gate) return _files.Count; } }

    public bool TryGet(string relativePath, long size, DateTime modifiedUtc, out string crc)
    {
        lock (_gate)
        {
            if (_files.TryGetValue(relativePath, out var e) && e.Size == size && e.ModifiedUtc == modifiedUtc)
            {
                crc = e.Crc;
                return true;
            }
        }
        crc = "";
        return false;
    }

    public void Set(string relativePath, long size, DateTime modifiedUtc, string crc)
    {
        lock (_gate)
        {
            _files.TryGetValue(relativePath, out var old);
            _files[relativePath] = new CrcEntry
            {
                Size = size, ModifiedUtc = modifiedUtc, Crc = crc,
                OriginalCrc = old?.OriginalCrc, OriginalSize = old?.OriginalSize, // survives later edits of the file
            };
            _byContent = null;
            _dirtyFiles.Add(relativePath);
        }
    }

    /// <summary>The app rewrote a file (e.g. turned it upright): stores the new CRC and remembers the content it had
    /// before, so the original on the phone is still recognised. A file rewritten twice keeps its first original.</summary>
    public void SetRewritten(string relativePath, string originalCrc, long originalSize, long size, DateTime modifiedUtc, string crc)
    {
        lock (_gate)
        {
            _files.TryGetValue(relativePath, out var old);
            _files[relativePath] = new CrcEntry
            {
                Size = size, ModifiedUtc = modifiedUtc, Crc = crc,
                OriginalCrc = old?.OriginalCrc ?? originalCrc,
                OriginalSize = old?.OriginalSize ?? originalSize,
            };
            _byContent = null;
            _dirtyFiles.Add(relativePath);
        }
    }

    /// <summary>Size the file had before the app rewrote it, or null if it was never rewritten.</summary>
    public long? OriginalSizeOf(string relativePath)
    {
        lock (_gate) return _files.TryGetValue(relativePath, out var e) ? e.OriginalSize : null;
    }

    /// <summary>Drops CRCs of files that no longer exist. Duplicate groups are kept.</summary>
    public int RemoveAllExcept(IReadOnlySet<string> existing)
    {
        lock (_gate)
        {
            var gone = _files.Keys.Where(k => !existing.Contains(k)).ToList();
            foreach (var k in gone)
            {
                _files.Remove(k);
                _dirtyFiles.Add(k);
            }
            if (gone.Count > 0) _byContent = null;
            return gone.Count;
        }
    }

    /// <summary>Archive files (relative paths) with this content that still exist, including files that had
    /// this content before the app rewrote them.</summary>
    public IReadOnlyList<string> FindByContent(string crc, long size)
    {
        List<string>? paths;
        lock (_gate)
        {
            _byContent ??= _files
                .Select(kv => (Key: (kv.Value.Crc, kv.Value.Size), Path: kv.Key))
                .Concat(_files
                    .Where(kv => kv.Value.OriginalCrc != null && kv.Value.OriginalSize != null)
                    .Select(kv => (Key: (kv.Value.OriginalCrc!, kv.Value.OriginalSize!.Value), Path: kv.Key)))
                .GroupBy(e => e.Key)
                .ToDictionary(g => g.Key, g => g.Select(e => e.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
            if (!_byContent.TryGetValue((crc, size), out paths)) return [];
            paths = paths.ToList();
        }
        return paths.Where(p => File.Exists(Path.Combine(Root, p))).ToList();
    }

    /// <summary>A known duplicate group containing a file of this name and size, if any.</summary>
    public DuplicateGroup? FindGroupFor(string fileName, long size)
    {
        lock (_gate)
        {
            var group = _groups.FirstOrDefault(g => g.Size == size &&
                g.Files.Any(f => string.Equals(Path.GetFileName(f), fileName, StringComparison.OrdinalIgnoreCase)));
            return group == null ? null : Copy(group);
        }
    }

    /// <summary>Remembers that these files have the same content. Merges with an existing group.
    /// Returns true if something new was learned.</summary>
    public bool RecordDuplicate(string crc, long size, IEnumerable<string> relativePaths)
    {
        lock (_gate)
        {
            var group = _groups.FirstOrDefault(g => g.Crc == crc && g.Size == size);
            if (group == null)
            {
                group = new DuplicateGroup { Crc = crc, Size = size, FirstFound = DateTime.Now };
                _groups.Add(group);
                _dirtyGroups.Add((crc, size));
            }
            bool changed = false;
            foreach (var p in relativePaths)
            {
                if (!group.Files.Contains(p, StringComparer.OrdinalIgnoreCase))
                {
                    group.Files.Add(p);
                    changed = true;
                }
            }
            if (changed)
            {
                group.Files.Sort(StringComparer.OrdinalIgnoreCase);
                _dirtyGroups.Add((crc, size));
            }
            return changed;
        }
    }

    public IReadOnlyList<DuplicateGroup> Groups
    {
        get { lock (_gate) return _groups.Select(Copy).ToList(); }
    }

    /// <summary>All (relative path, CRC, size) entries, for grouping.</summary>
    internal List<(string Path, string Crc, long Size)> Snapshot()
    {
        lock (_gate) return _files.Select(kv => (kv.Key, kv.Value.Crc, kv.Value.Size)).ToList();
    }

    public bool Exists(string relativePath) => File.Exists(Path.Combine(Root, relativePath));

    /// <summary>Writes the entries and groups that changed since the last save, in one transaction.</summary>
    public void Save()
    {
        // One writer at a time, so two saves cannot write the same rows in the wrong order.
        lock (_saveGate)
        {
            List<(string Path, CrcEntry? Entry)> files;
            List<DuplicateGroup> groups;
            lock (_gate)
            {
                if (_dirtyFiles.Count == 0 && _dirtyGroups.Count == 0) return;
                files = _dirtyFiles.Select(p => (p, _files.TryGetValue(p, out var e) ? Copy(e) : null)).ToList();
                groups = _groups.Where(g => _dirtyGroups.Contains((g.Crc, g.Size))).Select(Copy).ToList();
                _dirtyFiles.Clear();
                _dirtyGroups.Clear();
            }
            try
            {
                Write(files, groups);
            }
            catch
            {
                lock (_gate)
                {
                    foreach (var (p, _) in files) _dirtyFiles.Add(p);
                    foreach (var g in groups) _dirtyGroups.Add((g.Crc, g.Size));
                }
                throw;
            }
        }
    }

    private void Write(List<(string Path, CrcEntry? Entry)> files, List<DuplicateGroup> groups)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();

        using (var upsert = c.CreateCommand())
        using (var delete = c.CreateCommand())
        {
            upsert.Transaction = tx;
            upsert.CommandText = """
                INSERT INTO crc_files (path, size, modified, crc, original_crc, original_size)
                VALUES ($path, $size, $modified, $crc, $ocrc, $osize)
                ON CONFLICT(path) DO UPDATE SET size = excluded.size, modified = excluded.modified, crc = excluded.crc,
                    original_crc = excluded.original_crc, original_size = excluded.original_size
                """;
            var p = new (string Name, SqliteType Type)[]
                {
                    ("$path", SqliteType.Text), ("$size", SqliteType.Integer), ("$modified", SqliteType.Integer),
                    ("$crc", SqliteType.Text), ("$ocrc", SqliteType.Text), ("$osize", SqliteType.Integer),
                }
                .ToDictionary(x => x.Name, x => upsert.Parameters.Add(x.Name, x.Type));
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM crc_files WHERE path = $path";
            var dp = delete.Parameters.Add("$path", SqliteType.Text);

            foreach (var (path, e) in files)
            {
                if (e == null)
                {
                    dp.Value = path;
                    delete.ExecuteNonQuery();
                    continue;
                }
                p["$path"].Value = path;
                p["$size"].Value = e.Size;
                p["$modified"].Value = e.ModifiedUtc.Ticks;
                p["$crc"].Value = e.Crc;
                p["$ocrc"].Value = (object?)e.OriginalCrc ?? DBNull.Value;
                p["$osize"].Value = (object?)e.OriginalSize ?? DBNull.Value;
                upsert.ExecuteNonQuery();
            }
        }

        foreach (var g in groups)
        {
            long id;
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO duplicate_groups (crc, size, first_found) VALUES ($crc, $size, $first)
                    ON CONFLICT(crc, size) DO NOTHING;
                    SELECT id FROM duplicate_groups WHERE crc = $crc AND size = $size;
                    """;
                cmd.Parameters.AddWithValue("$crc", g.Crc);
                cmd.Parameters.AddWithValue("$size", g.Size);
                cmd.Parameters.AddWithValue("$first", g.FirstFound.ToString("o", CultureInfo.InvariantCulture));
                id = Convert.ToInt64(cmd.ExecuteScalar());
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR IGNORE INTO duplicate_files (group_id, path) VALUES ($id, $path)";
                cmd.Parameters.AddWithValue("$id", id);
                var path = cmd.Parameters.Add("$path", SqliteType.Text);
                foreach (var f in g.Files)
                {
                    path.Value = f;
                    cmd.ExecuteNonQuery();
                }
            }
        }
        tx.Commit();
    }

    public static string Format(uint crc) => crc.ToString("X8");

    public static string ComputeCrc(string path, CancellationToken ct = default)
    {
        var crc = new Crc32();
        var buffer = new byte[1024 * 1024];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            crc.Append(buffer.AsSpan(0, read));
        }
        return Format(crc.GetCurrentHashAsUInt32());
    }

    private static DuplicateGroup Copy(DuplicateGroup g) =>
        new() { Crc = g.Crc, Size = g.Size, Files = g.Files.ToList(), FirstFound = g.FirstFound };

    private static CrcEntry Copy(CrcEntry e) =>
        new() { Size = e.Size, ModifiedUtc = e.ModifiedUtc, Crc = e.Crc, OriginalCrc = e.OriginalCrc, OriginalSize = e.OriginalSize };
}
