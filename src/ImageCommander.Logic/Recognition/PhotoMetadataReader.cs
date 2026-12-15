using System.Globalization;
using System.Text.RegularExpressions;
using ImageCommander.Logic.Import;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.QuickTime;

namespace ImageCommander.Logic.Recognition;

/// <summary>Where the capture time of a photo comes from, best first.</summary>
public enum DateSource
{
    /// <summary>Camera's "date taken" (EXIF DateTimeOriginal, or the video's creation time).</summary>
    Exif = 0,
    /// <summary>Date in the file name, e.g. IMG-20240429-WA0000.jpg (WhatsApp keeps no EXIF).</summary>
    FileName = 1,
    /// <summary>File modification time; least reliable.</summary>
    FileDate = 2,
}

/// <param name="Details">Resolution, camera and exposure, read from the same metadata.</param>
public sealed record PhotoMetadata(DateTime Taken, DateSource Source, double? Latitude, double? Longitude, PictureDetails? Details = null);

/// <summary>Reads capture time and GPS position from JPEG/HEIC/PNG (EXIF) and MP4/MOV (QuickTime) files.</summary>
public static partial class PhotoMetadataReader
{
    // ISO 6709 as written by phones into videos: "+48.1374+011.5755+519.000/"
    [GeneratedRegex(@"^\s*(?<lat>[+-]\d{1,2}(?:\.\d+)?)(?<lon>[+-]\d{1,3}(?:\.\d+)?)")]
    private static partial Regex Iso6709();

    /// <summary>Reads the file's metadata. Throws <see cref="IOException"/> if the file cannot be opened;
    /// a file whose metadata cannot be parsed falls back to the file name or file date.</summary>
    /// <param name="content">The file's bytes if already read (the analysis rates the picture from them too),
    /// so the file is not read a second time.</param>
    public static PhotoMetadata Read(string path, DateTime? now = null, byte[]? content = null)
    {
        var today = now ?? DateTime.Now;
        IReadOnlyList<MetadataExtractor.Directory> dirs;
        try
        {
            if (content != null)
            {
                using var stream = new MemoryStream(content, writable: false);
                dirs = ImageMetadataReader.ReadMetadata(stream);
            }
            else dirs = ImageMetadataReader.ReadMetadata(path);
        }
        catch (ImageProcessingException)
        {
            dirs = [];
        }
        catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException)
        {
            dirs = []; // corrupt or unusual file: use the fallbacks
        }

        var (lat, lon) = ReadLocation(dirs);
        var details = PictureDetails.From(dirs, content?.LongLength ?? new FileInfo(path).Length);

        if (ReadTaken(dirs) is { } taken && FileNameDate.IsPlausibleYear(taken.Year, today))
            return new PhotoMetadata(taken, DateSource.Exif, lat, lon, details);

        if (FileNameDate.TryParse(Path.GetFileName(path), out var fromName, out _, today))
            return new PhotoMetadata(fromName, DateSource.FileName, lat, lon, details);

        return new PhotoMetadata(File.GetLastWriteTime(path), DateSource.FileDate, lat, lon, details);
    }

    private static DateTime? ReadTaken(IReadOnlyList<MetadataExtractor.Directory> dirs)
    {
        foreach (var d in dirs.OfType<ExifSubIfdDirectory>())
        {
            if (d.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out var dt)) return dt;
            if (d.TryGetDateTime(ExifDirectoryBase.TagDateTimeDigitized, out dt)) return dt;
        }

        foreach (var d in dirs.OfType<QuickTimeMovieHeaderDirectory>())
        {
            // QuickTime stores UTC; 1904-01-01 means "not set".
            if (d.TryGetDateTime(QuickTimeMovieHeaderDirectory.TagCreated, out var dt) && dt.Year > 1990)
                return DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToLocalTime();
        }

        return null;
    }

    private static (double?, double?) ReadLocation(IReadOnlyList<MetadataExtractor.Directory> dirs)
    {
        foreach (var gps in dirs.OfType<GpsDirectory>())
        {
            var loc = gps.GetGeoLocation();
            if (loc is { IsZero: false } && IsValid(loc.Value.Latitude, loc.Value.Longitude))
                return (loc.Value.Latitude, loc.Value.Longitude);
        }

        // Videos: some QuickTime tag carries an ISO 6709 string (Android: "©xyz", Apple: "location.ISO6709").
        foreach (var d in dirs.Where(d => d.Name.Contains("QuickTime", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var tag in d.Tags)
            {
                if (!tag.Name.Contains("location", StringComparison.OrdinalIgnoreCase) &&
                    !tag.Name.Contains("gps", StringComparison.OrdinalIgnoreCase) &&
                    !tag.Name.Contains("xyz", StringComparison.OrdinalIgnoreCase)) continue;
                var m = Iso6709().Match(tag.Description ?? "");
                if (!m.Success) continue;
                var lat = double.Parse(m.Groups["lat"].Value, CultureInfo.InvariantCulture);
                var lon = double.Parse(m.Groups["lon"].Value, CultureInfo.InvariantCulture);
                if (IsValid(lat, lon) && (lat != 0 || lon != 0)) return (lat, lon);
            }
        }

        return (null, null);
    }

    private static bool IsValid(double lat, double lon) => lat is >= -90 and <= 90 && lon is >= -180 and <= 180;
}
