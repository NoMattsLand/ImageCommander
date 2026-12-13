using System.IO.Hashing;
using System.Text.Json;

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
    /// <summary>Paths relative to the archive root, e.g. <c>2025\20250101_120000.jpg</c>.</summary>
    public List<string> Files { get; set; } = new();
    public DateTime FirstFound { get; set; }
}

/// <summary>
/// JSON file <c>_crc-index.json</c> in the archive root: the CRC32 of every picture (so it is computed only once)
/// and the duplicate groups found so far. One shared instance per archive folder, safe to use from several threads.
/// </summary>
public sealed class CrcIndex
{
    public const string FileName = "_crc-index.json";

    private static readonly Dictionary<string, CrcIndex> Instances = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly Data _data;
    private Dictionary<(string Crc, long Size), List<string>>? _byContent;
    private bool _dirty;

    private sealed class Data
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, CrcEntry> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<DuplicateGroup> Duplicates { get; set; } = new();
    }

    public string Root { get; }
    public string FilePath => Path.Combine(Root, FileName);

    private CrcIndex(string root, Data data)
    {
        Root = root;
        _data = data;
    }

    /// <summary>The shared index of an archive folder, loaded from disk the first time.</summary>
    public static CrcIndex For(string root)
    {
        root = Path.GetFullPath(root).TrimEnd('\\');
        lock (Instances)
        {
            if (!Instances.TryGetValue(root, out var index))
                Instances[root] = index = Load(root);
            return index;
        }
    }

    /// <summary>Loads without sharing, for tests.</summary>
    public static CrcIndex LoadUnshared(string root) => Load(Path.GetFullPath(root).TrimEnd('\\'));

    private static CrcIndex Load(string root)
    {
        var path = Path.Combine(root, FileName);
        Data data = new();
        try
        {
            if (File.Exists(path))
            {
                data = JsonSerializer.Deserialize<Data>(File.ReadAllText(path), Json) ?? new();
                data.Files = new Dictionary<string, CrcEntry>(data.Files, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (JsonException)
        {
            // Keep the broken file for inspection and start over; the CRCs are recomputed.
            try { File.Move(path, path + $".broken-{DateTime.Now:yyyyMMdd-HHmmss}"); } catch { }
            data = new();
        }
        return new CrcIndex(root, data);
    }

    public int Count { get { lock (_gate) return _data.Files.Count; } }

    public bool TryGet(string relativePath, long size, DateTime modifiedUtc, out string crc)
    {
        lock (_gate)
        {
            if (_data.Files.TryGetValue(relativePath, out var e) && e.Size == size && e.ModifiedUtc == modifiedUtc)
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
            _data.Files.TryGetValue(relativePath, out var old);
            _data.Files[relativePath] = new CrcEntry
            {
                Size = size, ModifiedUtc = modifiedUtc, Crc = crc,
                OriginalCrc = old?.OriginalCrc, OriginalSize = old?.OriginalSize, // survives later edits of the file
            };
            _byContent = null;
            _dirty = true;
        }
    }

    /// <summary>The app rewrote a file (e.g. turned it upright): stores the new CRC and remembers the content it had
    /// before, so the original on the phone is still recognised. A file rewritten twice keeps its first original.</summary>
    public void SetRewritten(string relativePath, string originalCrc, long originalSize, long size, DateTime modifiedUtc, string crc)
    {
        lock (_gate)
        {
            _data.Files.TryGetValue(relativePath, out var old);
            _data.Files[relativePath] = new CrcEntry
            {
                Size = size, ModifiedUtc = modifiedUtc, Crc = crc,
                OriginalCrc = old?.OriginalCrc ?? originalCrc,
                OriginalSize = old?.OriginalSize ?? originalSize,
            };
            _byContent = null;
            _dirty = true;
        }
    }

    /// <summary>Size the file had before the app rewrote it, or null if it was never rewritten.</summary>
    public long? OriginalSizeOf(string relativePath)
    {
        lock (_gate) return _data.Files.TryGetValue(relativePath, out var e) ? e.OriginalSize : null;
    }

    /// <summary>Drops CRCs of files that no longer exist. Duplicate groups are kept.</summary>
    public int RemoveAllExcept(IReadOnlySet<string> existing)
    {
        lock (_gate)
        {
            var gone = _data.Files.Keys.Where(k => !existing.Contains(k)).ToList();
            foreach (var k in gone) _data.Files.Remove(k);
            if (gone.Count > 0) { _byContent = null; _dirty = true; }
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
            _byContent ??= _data.Files
                .Select(kv => (Key: (kv.Value.Crc, kv.Value.Size), Path: kv.Key))
                .Concat(_data.Files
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
            var group = _data.Duplicates.FirstOrDefault(g => g.Size == size &&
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
            var group = _data.Duplicates.FirstOrDefault(g => g.Crc == crc && g.Size == size);
            if (group == null)
            {
                group = new DuplicateGroup { Crc = crc, Size = size, FirstFound = DateTime.Now };
                _data.Duplicates.Add(group);
                _dirty = true;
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
            if (changed) { group.Files.Sort(StringComparer.OrdinalIgnoreCase); _dirty = true; }
            return changed;
        }
    }

    public IReadOnlyList<DuplicateGroup> Groups
    {
        get { lock (_gate) return _data.Duplicates.Select(Copy).ToList(); }
    }

    /// <summary>All (relative path, CRC, size) entries, for grouping.</summary>
    internal List<(string Path, string Crc, long Size)> Snapshot()
    {
        lock (_gate) return _data.Files.Select(kv => (kv.Key, kv.Value.Crc, kv.Value.Size)).ToList();
    }

    public bool Exists(string relativePath) => File.Exists(Path.Combine(Root, relativePath));

    /// <summary>Writes the JSON file if anything changed (write to temp file, then replace).</summary>
    public void Save()
    {
        string json;
        lock (_gate)
        {
            if (!_dirty) return;
            json = JsonSerializer.Serialize(_data, Json);
            _dirty = false;
        }
        try
        {
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
            lock (_gate) _dirty = true;
            throw;
        }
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
}
