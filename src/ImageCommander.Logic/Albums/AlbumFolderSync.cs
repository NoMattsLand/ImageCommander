using System.Runtime.InteropServices;
using ImageCommander.Logic.Infrastructure;
using ImageCommander.Logic.Recognition;

namespace ImageCommander.Logic.Albums;

/// <summary>What bringing an album folder up to date would do. <paramref name="Extra"/>: files in the folder that
/// are not (or no longer) in the album; they are only removed after the user agreed.
/// <paramref name="Missing"/>: album pictures no longer in the archive (left alone).</summary>
public sealed record AlbumSyncPlan(
    string Folder,
    IReadOnlyList<(string Source, string Target)> ToCopy,
    IReadOnlyList<string> Extra,
    IReadOnlyList<string> Missing,
    int UpToDate);

public sealed record AlbumSyncResult(int Copied, int Removed, int Failed, IReadOnlyList<string> Errors);

/// <summary>Copies the pictures of an album into <c>&lt;archive&gt;\Alben\&lt;album name&gt;</c>.</summary>
public static class AlbumFolderSync
{
    private const string PartialExtension = ".icpartial";

    /// <summary>Folder name for an album name: characters Windows does not allow become "_".</summary>
    public static string FolderName(string albumName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = string.Concat(albumName.Trim().Select(ch => invalid.Contains(ch) ? '_' : ch)).TrimEnd('.', ' ');
        return name.Length == 0 ? "Album" : name;
    }

    public static string FolderPath(string root, string albumName) =>
        Path.Combine(ArchiveLayout.AlbumsRoot(root), FolderName(albumName));

    /// <summary>Compares the folder with the album. A copy counts as current while its size and modification time
    /// match the original (copies keep the original's time; turning a picture changes its size).</summary>
    public static AlbumSyncPlan Plan(string root, string albumName, IReadOnlyList<AlbumEntry> entries)
    {
        var folder = FolderPath(root, albumName);
        var toCopy = new List<(string, string)>();
        var missing = new List<string>();
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int upToDate = 0;

        foreach (var entry in entries)
        {
            expected.Add(entry.FileName);
            var source = new FileInfo(Path.Combine(root, entry.RelativePath));
            if (!source.Exists) { missing.Add(entry.RelativePath); continue; }
            var target = new FileInfo(Path.Combine(folder, entry.FileName));
            if (target.Exists && target.Length == source.Length && target.LastWriteTimeUtc == source.LastWriteTimeUtc)
                upToDate++;
            else
                toCopy.Add((source.FullName, target.FullName));
        }

        var extra = new List<string>();
        if (Directory.Exists(folder))
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
            foreach (var file in Directory.EnumerateFiles(folder, "*", options))
            {
                var name = Path.GetFileName(file);
                if (!expected.Contains(name) && !name.EndsWith(PartialExtension, StringComparison.OrdinalIgnoreCase))
                    extra.Add(file);
            }
        }
        extra.Sort(StringComparer.OrdinalIgnoreCase);
        return new AlbumSyncPlan(folder, toCopy, extra, missing, upToDate);
    }

    /// <summary>Creates the folder, copies new and changed pictures (each through a temporary file, so the folder
    /// never holds half a picture) and, if <paramref name="removeExtra"/>, removes the extra files
    /// (to the recycle bin if <paramref name="toRecycleBin"/>).</summary>
    public static AlbumSyncResult Apply(AlbumSyncPlan plan, bool removeExtra, bool toRecycleBin = true, CancellationToken ct = default)
    {
        int copied = 0, removed = 0;
        var errors = new List<string>();
        Directory.CreateDirectory(plan.Folder);

        foreach (var (source, target) in plan.ToCopy)
        {
            ct.ThrowIfCancellationRequested();
            var tmp = target + PartialExtension;
            try
            {
                File.Copy(source, tmp, overwrite: true);
                File.SetLastWriteTimeUtc(tmp, File.GetLastWriteTimeUtc(source));
                File.Move(tmp, target, overwrite: true);
                copied++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{Path.GetFileName(target)}: {ex.Message}");
                try { File.Delete(tmp); } catch { /* best effort */ }
            }
        }

        if (removeExtra)
        {
            foreach (var file in plan.Extra)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (toRecycleBin) RecycleBin.Delete(file);
                    else File.Delete(file);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
                }
            }
        }

        return new AlbumSyncResult(copied, removed, errors.Count, errors);
    }
}

/// <summary>Moves files to the Windows recycle bin, so a removed album picture can be brought back.</summary>
public static class RecycleBin
{
    public static void Delete(string path)
    {
        var op = new ShFileOpStruct
        {
            wFunc = FoDelete,
            pFrom = Path.GetFullPath(path) + "\0", // the marshaller adds the second terminating zero
            fFlags = FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi,
        };
        int result = SHFileOperation(ref op);
        if (result != 0 || op.fAnyOperationsAborted)
            throw new IOException($"Konnte nicht in den Papierkorb verschoben werden (Fehler 0x{result:X}).");
    }

    private const uint FoDelete = 3;
    private const ushort FofSilent = 0x4, FofNoConfirmation = 0x10, FofAllowUndo = 0x40, FofNoErrorUi = 0x400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOpStruct op);
}
