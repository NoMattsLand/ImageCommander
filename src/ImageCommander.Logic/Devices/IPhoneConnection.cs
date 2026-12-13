namespace ImageCommander.Logic.Devices;

/// <summary>A file on the phone.</summary>
/// <param name="FullPath">Full device path, e.g. <c>\Internal shared storage\DCIM\Camera\20250101_120000.jpg</c>.</param>
/// <param name="Name">File name without directory.</param>
/// <param name="Length">Size in bytes as reported by the phone (0 if unknown).</param>
/// <param name="Modified">Last write (or creation) time as reported by the phone, if any.</param>
public sealed record PhoneFile(string FullPath, string Name, long Length, DateTime? Modified);

/// <summary>
/// An open connection to a phone's file system. Implementations may throw any exception
/// when the device goes away; the importer treats those as source errors.
/// </summary>
public interface IPhoneConnection : IDisposable
{
    /// <summary>Top level storages, e.g. <c>\Internal shared storage</c> and an SD card.
    /// Empty while the phone is locked or not in "File transfer" mode.</summary>
    IReadOnlyList<string> GetStorageRoots();

    bool DirectoryExists(string path);

    IEnumerable<string> GetDirectories(string path);

    IEnumerable<PhoneFile> GetFiles(string path);

    Stream OpenRead(PhoneFile file);

    /// <summary>True if the device is still attached and answering.</summary>
    bool IsAlive();
}

public static class PhonePath
{
    public const char Separator = '\\';

    public static string Combine(string root, string relative)
    {
        relative = relative.Replace('/', Separator).Trim(Separator);
        return root.TrimEnd(Separator) + Separator + relative;
    }

    public static string GetName(string path)
    {
        var trimmed = path.TrimEnd(Separator);
        var i = trimmed.LastIndexOf(Separator);
        return i < 0 ? trimmed : trimmed[(i + 1)..];
    }
}
