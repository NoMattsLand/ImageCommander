using ImageCommander.Logic.Devices;

namespace ImageCommander.Logic.Tests;

/// <summary>In-memory phone. Paths use the MTP style: \Storage\DCIM\Camera\x.jpg</summary>
internal sealed class FakePhone : IPhoneConnection
{
    private readonly Dictionary<string, (byte[] Data, DateTime Modified)> _files = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Roots { get; } = [@"\Interner gemeinsamer Speicher"];
    public bool Alive { get; set; } = true;

    /// <summary>Called before each chunk read with (file name, bytes read so far); throw to simulate failures.</summary>
    public Action<string, long>? OnRead { get; set; }

    public void Add(string relativePath, int size, DateTime? modified = null, byte fill = 1, string? root = null)
    {
        var data = new byte[size];
        Array.Fill(data, fill);
        _files[PhonePath.Combine(root ?? Roots[0], relativePath)] = (data, modified ?? new DateTime(2025, 6, 1));
    }

    public void AddData(string relativePath, byte[] data, DateTime? modified = null) =>
        _files[PhonePath.Combine(Roots[0], relativePath)] = (data, modified ?? new DateTime(2025, 6, 1));

    public IReadOnlyList<string> GetStorageRoots() => Alive ? Roots : throw new IOException("gone");

    public bool DirectoryExists(string path) =>
        _files.Keys.Any(k => k.StartsWith(path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

    public IEnumerable<string> GetDirectories(string path)
    {
        var prefix = path.TrimEnd('\\') + "\\";
        return _files.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(k => k[prefix.Length..]).Where(r => r.Contains('\\'))
            .Select(r => prefix + r[..r.IndexOf('\\')]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IEnumerable<PhoneFile> GetFiles(string path)
    {
        var prefix = path.TrimEnd('\\') + "\\";
        return _files.Where(kv => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !kv.Key[prefix.Length..].Contains('\\'))
            .Select(kv => new PhoneFile(kv.Key, PhonePath.GetName(kv.Key), kv.Value.Data.Length, kv.Value.Modified)).ToList();
    }

    public Stream OpenRead(PhoneFile file)
    {
        if (!Alive) throw new IOException("gone");
        return new FakeStream(this, file.Name, _files[file.FullPath].Data);
    }

    public bool IsAlive() => Alive;

    public void Dispose() { }

    private sealed class FakeStream(FakePhone phone, string name, byte[] data) : MemoryStream(data, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!phone.Alive) throw new IOException("device removed");
            phone.OnRead?.Invoke(name, Position);
            return base.Read(buffer, offset, Math.Min(count, 64 * 1024));
        }
    }
}
