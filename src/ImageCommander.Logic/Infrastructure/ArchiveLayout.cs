namespace ImageCommander.Logic.Infrastructure;

/// <summary>Folders of the archive. The album folders (<c>Alben</c>) hold copies of archive pictures, so every
/// scan of the archive (analysis, duplicates, orientation) skips them.</summary>
public static class ArchiveLayout
{
    public const string AlbumsFolderName = "Alben";

    public static string AlbumsRoot(string root) => Path.Combine(root, AlbumsFolderName);

    /// <summary>Every visible file of the archive, without the album folders.</summary>
    public static IEnumerable<FileInfo> EnumerateFiles(string root)
    {
        var top = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };
        var deep = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };
        var dir = new DirectoryInfo(root);
        foreach (var file in dir.EnumerateFiles("*", top)) yield return file;
        foreach (var sub in dir.EnumerateDirectories("*", top))
        {
            if (sub.Name.Equals(AlbumsFolderName, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var file in sub.EnumerateFiles("*", deep)) yield return file;
        }
    }
}
