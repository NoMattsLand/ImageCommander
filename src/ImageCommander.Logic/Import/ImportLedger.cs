using System.Text;

namespace ImageCommander.Logic.Import;

/// <summary>
/// Remembers which files of one phone were already imported, so a picture you later delete or move
/// in the archive is not copied again. One line per file, appended and flushed right after the file
/// is safely in place, so an abort never loses or invents entries.
/// </summary>
public sealed class ImportLedger : IDisposable
{
    private readonly HashSet<string> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly StreamWriter? _writer;

    public ImportLedger(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        if (File.Exists(filePath))
        {
            foreach (var line in File.ReadLines(filePath, Encoding.UTF8))
                if (line.Length > 0) _entries.Add(line);
        }
        var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
    }

    /// <summary>In-memory ledger, for tests.</summary>
    public ImportLedger() { }

    public int Count => _entries.Count;

    public static string KeyFor(string relativePath, long length) =>
        $"{length}\t{relativePath.Replace('/', '\\').Trim('\\')}";

    public bool Contains(string relativePath, long length) => _entries.Contains(KeyFor(relativePath, length));

    public void Add(string relativePath, long length)
    {
        var key = KeyFor(relativePath, length);
        if (_entries.Add(key))
            _writer?.WriteLine(key);
    }

    public void Dispose() => _writer?.Dispose();
}
