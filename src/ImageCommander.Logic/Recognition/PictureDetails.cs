using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.QuickTime;

namespace ImageCommander.Logic.Recognition;

/// <summary>What the preview shows about a picture or video besides time and place, read from the file itself.</summary>
/// <param name="Width">Width as shown (upright), or null if unknown.</param>
/// <param name="Camera">"Samsung Galaxy S23", or null.</param>
/// <param name="Exposure">"f/1.8 · 1/120 s · ISO 50 · 24 mm", or null.</param>
/// <param name="Duration">Length of a video, or null.</param>
/// <param name="Orientation">EXIF orientation: 1 upright, 3 upside down, 6 and 8 turned by 90°; 2, 4, 5, 7 mirrored.</param>
/// <param name="Exif">All EXIF and GPS tags as JSON: {"Exif IFD0": {"Make": "samsung", …}, "GPS": {…}}, or null.</param>
public sealed record PictureDetails(
    int? Width,
    int? Height,
    long FileSize,
    string? Camera,
    string? Lens,
    string? Exposure,
    TimeSpan? Duration,
    int Orientation = 1,
    string? Exif = null)
{
    /// <summary>"um 90° gedreht gespeichert (wird aufrecht angezeigt)", or null when upright.</summary>
    public string? OrientationText => Orientation switch
    {
        3 => "auf dem Kopf gespeichert (EXIF-Drehung 180°)",
        6 => "um 90° gedreht gespeichert (EXIF-Drehung 90° rechts)",
        8 => "um 90° gedreht gespeichert (EXIF-Drehung 90° links)",
        2 or 4 or 5 or 7 => $"gespiegelt gespeichert (EXIF-Orientierung {Orientation})",
        _ => null,
    };

    /// <summary>The EXIF tags as lines "Gruppe · Name: Wert", for showing them all.</summary>
    public IEnumerable<string> ExifLines()
    {
        if (Exif == null) yield break;
        Dictionary<string, Dictionary<string, string>>? groups;
        try { groups = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(Exif); }
        catch (JsonException) { yield break; }
        if (groups == null) yield break;
        foreach (var (group, tags) in groups)
            foreach (var (name, value) in tags)
                yield return $"{group} · {name}: {value}";
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>EXIF (IFD0, Sub-IFD, Interop, thumbnail) and GPS tags with their readable values; binary blobs and
    /// the maker's private notes are left out.</summary>
    private static string? ReadExif(IReadOnlyList<MetadataExtractor.Directory> dirs)
    {
        var groups = new Dictionary<string, Dictionary<string, string>>();
        foreach (var d in dirs.Where(d => d is ExifDirectoryBase or GpsDirectory))
        {
            var tags = groups.TryGetValue(d.Name, out var existing) ? existing : new Dictionary<string, string>();
            foreach (var tag in d.Tags)
            {
                var value = Text(tag.Description);
                if (value == null || value.Length > 300 || tag.Name.StartsWith("Unknown tag", StringComparison.Ordinal)) continue;
                tags.TryAdd(tag.Name, value);
            }
            if (tags.Count > 0) groups[d.Name] = tags;
        }
        return groups.Count == 0 ? null : JsonSerializer.Serialize(groups, JsonOptions);
    }

    /// <summary>"4000 × 3000 (12,0 MP)", or null.</summary>
    public string? ResolutionText => Width is > 0 && Height is > 0
        ? $"{Width} × {Height} ({Width.Value * (double)Height.Value / 1_000_000:0.0} MP)"
        : null;

    /// <summary>Reads the details; a file whose metadata cannot be parsed still gives its size.
    /// Throws <see cref="IOException"/> if the file cannot be opened.</summary>
    public static PictureDetails Read(string path)
    {
        long size = new FileInfo(path).Length;
        IReadOnlyList<MetadataExtractor.Directory> dirs;
        try
        {
            dirs = ImageMetadataReader.ReadMetadata(path);
        }
        catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException)
        {
            dirs = [];
        }
        return From(dirs, size);
    }

    /// <summary>The details from metadata already read (as <see cref="PhotoMetadataReader"/> does for time and place).</summary>
    public static PictureDetails From(IReadOnlyList<MetadataExtractor.Directory> dirs, long fileSize)
    {
        long size = fileSize;
        var (width, height) = ReadSize(dirs);
        var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
        int orientation = ifd0 != null && ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out var o) && o is >= 1 and <= 8 ? o : 1;
        if (orientation is >= 5 and <= 8)
            (width, height) = (height, width); // stored sideways, shown upright

        var sub = dirs.OfType<ExifSubIfdDirectory>().FirstOrDefault();
        return new PictureDetails(width, height, size, ReadCamera(ifd0), Text(sub?.GetDescription(ExifDirectoryBase.TagLensModel)),
            ReadExposure(sub), ReadDuration(dirs), orientation, ReadExif(dirs));
    }

    /// <summary>The largest width × height any part of the file names: the picture itself, not its embedded thumbnail;
    /// for videos the video track.</summary>
    private static (int?, int?) ReadSize(IReadOnlyList<MetadataExtractor.Directory> dirs)
    {
        int bestW = 0, bestH = 0;
        foreach (var d in dirs)
        {
            int? w = null, h = null;
            foreach (var tag in d.Tags)
            {
                var name = tag.Name;
                bool isWidth = name.Equals("Image Width", StringComparison.OrdinalIgnoreCase) || name.Equals("Exif Image Width", StringComparison.OrdinalIgnoreCase)
                               || name.Equals("Width", StringComparison.OrdinalIgnoreCase);
                bool isHeight = name.Equals("Image Height", StringComparison.OrdinalIgnoreCase) || name.Equals("Exif Image Height", StringComparison.OrdinalIgnoreCase)
                                || name.Equals("Height", StringComparison.OrdinalIgnoreCase);
                if (!isWidth && !isHeight) continue;
                if (!d.TryGetInt32(tag.Type, out var value) || value <= 0 || value > 100_000) continue;
                if (isWidth) w ??= value; else h ??= value;
            }
            if (w is { } ww && h is { } hh && (long)ww * hh > (long)bestW * bestH) (bestW, bestH) = (ww, hh);
        }
        return bestW > 0 ? (bestW, bestH) : (null, null);
    }

    private static string? ReadCamera(ExifIfd0Directory? ifd0)
    {
        if (ifd0 == null) return null;
        var make = Text(ifd0.GetDescription(ExifDirectoryBase.TagMake));
        var model = Text(ifd0.GetDescription(ExifDirectoryBase.TagModel));
        if (model == null) return make;
        if (make == null || model.StartsWith(make, StringComparison.OrdinalIgnoreCase)) return model;
        // "samsung" + "SM-S911B" → "Samsung SM-S911B"
        return $"{CultureInfo.CurrentCulture.TextInfo.ToTitleCase(make.ToLowerInvariant())} {model}";
    }

    private static string? ReadExposure(ExifSubIfdDirectory? sub)
    {
        if (sub == null) return null;
        var parts = new List<string>();
        if (sub.TryGetRational(ExifDirectoryBase.TagFNumber, out var f) && f.Denominator != 0 && f.ToDouble() > 0)
            parts.Add($"f/{f.ToDouble().ToString("0.#", CultureInfo.CurrentCulture)}");
        if (sub.TryGetRational(ExifDirectoryBase.TagExposureTime, out var t) && t.Denominator != 0 && t.ToDouble() > 0)
            parts.Add(ExposureTime(t.ToDouble()));
        if (sub.TryGetInt32(ExifDirectoryBase.TagIsoEquivalent, out var iso) && iso > 0)
            parts.Add($"ISO {iso}");
        if (sub.TryGetInt32(ExifDirectoryBase.Tag35MMFilmEquivFocalLength, out var mm35) && mm35 > 0)
            parts.Add($"{mm35} mm (KB)");
        else if (sub.TryGetRational(ExifDirectoryBase.TagFocalLength, out var mm) && mm.Denominator != 0 && mm.ToDouble() > 0)
            parts.Add($"{mm.ToDouble().ToString("0.#", CultureInfo.CurrentCulture)} mm");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    /// <summary>"1/120 s" for short times, "0,5 s" or "2 s" for long ones.</summary>
    public static string ExposureTime(double seconds) => seconds < 0.3
        ? $"1/{Math.Round(1 / seconds):0} s"
        : $"{seconds.ToString("0.#", CultureInfo.CurrentCulture)} s";

    private static TimeSpan? ReadDuration(IReadOnlyList<MetadataExtractor.Directory> dirs)
    {
        foreach (var d in dirs.OfType<QuickTimeMovieHeaderDirectory>())
        {
            // stored as a TimeSpan by newer versions of the reader, as units of the time scale by older ones
            var value = d.GetObject(QuickTimeMovieHeaderDirectory.TagDuration);
            if (value is TimeSpan span && span > TimeSpan.Zero) return span;
            if (value != null && d.TryGetInt64(QuickTimeMovieHeaderDirectory.TagDuration, out var units)
                && d.TryGetInt64(QuickTimeMovieHeaderDirectory.TagTimeScale, out var scale) && scale > 0 && units > 0)
                return TimeSpan.FromSeconds((double)units / scale);
        }
        return null;
    }

    private static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().TrimEnd('\0');
}
