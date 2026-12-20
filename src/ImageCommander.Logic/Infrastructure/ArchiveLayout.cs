using System.Globalization;

namespace ImageCommander.Logic.Infrastructure;

/// <summary>Folders of the archive: the pictures in <c>Photos\&lt;year&gt;</c>, the album folders in <c>Alben</c>.
/// Every scan of the archive (analysis, duplicates, orientation) looks only in <c>Photos</c>: the album folders
/// hold copies of those pictures, and anything else in the archive folder is not part of the archive.</summary>
public static class ArchiveLayout
{
    public const string AlbumsFolderName = "Alben";
    public const string PhotosFolderName = "Photos";

    public static string AlbumsRoot(string root) => Path.Combine(root, AlbumsFolderName);

    public static string PhotosRoot(string root) => Path.Combine(root, PhotosFolderName);

    /// <summary>Folder the importers copy the pictures of a year into: <c>&lt;archive&gt;\Photos\&lt;year&gt;</c>.</summary>
    public static string YearFolder(string root, int year) => Path.Combine(PhotosRoot(root), YearName(year));

    /// <summary>Path relative to the archive root of a picture in a year folder.</summary>
    public static string YearRelativePath(int year, string fileName) => Path.Combine(PhotosFolderName, YearName(year), fileName);

    /// <summary>A folder name like "2024".</summary>
    public static bool IsYearFolderName(string name) => name.Length == 4 && name.All(char.IsAsciiDigit);

    private static string YearName(int year) => year.ToString(CultureInfo.InvariantCulture);

    /// <summary>True for a path (relative to the archive root) inside a year folder: <c>Photos\2024\…</c>.</summary>
    public static bool IsInYearFolder(string relativePath)
    {
        var parts = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 && parts[0].Equals(PhotosFolderName, StringComparison.OrdinalIgnoreCase) && IsYearFolderName(parts[1]);
    }

    /// <summary>The pictures of the year folders only (<c>Photos\&lt;year&gt;</c>): the duplicate search looks
    /// nowhere else, so album folders, photo book exports and other copies never count as duplicates.</summary>
    public static IEnumerable<FileInfo> EnumerateYearFiles(string root)
    {
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Archivordner nicht gefunden: {root}");
        var photos = new DirectoryInfo(PhotosRoot(root));
        if (!photos.Exists) return [];
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };
        return photos.EnumerateDirectories()
            .Where(d => IsYearFolderName(d.Name) && (d.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) == 0)
            .SelectMany(d => d.EnumerateFiles("*", options));
    }

    /// <summary>Every visible file of the archive: everything below <c>Photos</c>. Files directly in the archive
    /// folder and other folders there are not part of the archive; <c>Alben</c> only holds copies.</summary>
    public static IEnumerable<FileInfo> EnumerateFiles(string root)
    {
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Archivordner nicht gefunden: {root}");
        var photos = new DirectoryInfo(PhotosRoot(root));
        if (!photos.Exists) return [];
        return photos.EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        });
    }
}
