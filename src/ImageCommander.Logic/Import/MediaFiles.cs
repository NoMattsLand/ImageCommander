namespace ImageCommander.Logic.Import;

/// <summary>Which files count as pictures and videos, on the phone and in the archive.</summary>
public static class MediaFiles
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".heic", ".heif", ".webp", ".gif", ".dng", ".bmp",
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".3gp", ".mov", ".mkv", ".webm",
    };

    public static bool IsMedia(string fileName, bool includeVideos)
    {
        if (fileName.StartsWith('.')) return false; // .nomedia, hidden/trashed files, our .icpartial files
        var ext = Path.GetExtension(fileName);
        return ImageExtensions.Contains(ext) || (includeVideos && VideoExtensions.Contains(ext));
    }

    public static bool IsPicture(string fileName) =>
        !Path.GetFileName(fileName).StartsWith('.') && ImageExtensions.Contains(Path.GetExtension(fileName));
}
