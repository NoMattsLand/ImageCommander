using ImageCommander.Logic.Infrastructure;
using System.IO;
using System.IO.Hashing;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageCommander.Logic.Duplicates;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Jpeg;

namespace ImageCommander.Logic.Alignment;

/// <summary>A picture whose pixels are stored sideways or upside down, with an EXIF tag saying how to turn it.
/// Viewers that ignore the tag (TVs, old programs, some websites) show it the wrong way round.</summary>
public sealed record RotatedPicture(string RelativePath, int Orientation, int Width, int Height, long Size, DateTime Modified)
{
    /// <summary>What the fix does, in German for the UI.</summary>
    public string Description => Orientation switch
    {
        2 => "gespiegelt",
        3 => "auf dem Kopf (180°)",
        4 => "auf dem Kopf, gespiegelt",
        5 => "90° links, gespiegelt",
        6 => "90° nach rechts drehen",
        7 => "90° rechts, gespiegelt",
        8 => "90° nach links drehen",
        _ => "aufrecht",
    };
}

public sealed record OrientationScanProgress(int FilesTotal, int FilesDone, int Found, string? CurrentFile);

public sealed record OrientationFixResult(string RelativePath, string OldCrc, long OldSize, string NewCrc, long NewSize, bool Lossless);

/// <summary>Finds JPEGs with an EXIF orientation other than "upright" and turns their pixels upright.</summary>
public static class Orientation
{
    private const string OrientationQuery = "/app1/ifd/{ushort=274}";
    private const string ExifWidthQuery = "/app1/ifd/exif/{ushort=40962}";
    private const string ExifHeightQuery = "/app1/ifd/exif/{ushort=40963}";

    public static bool IsFixable(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() is ".jpg" or ".jpeg";

    /// <summary>All JPEGs in the archive whose EXIF orientation is not 1 (upright), sorted by path.
    /// Files are read in parallel; <paramref name="maxDegreeOfParallelism"/> -1 leaves the count to the thread pool.</summary>
    public static List<RotatedPicture> Scan(string root, Action<OrientationScanProgress>? progress = null,
        Action<string>? log = null, CancellationToken ct = default, int maxDegreeOfParallelism = -1)
    {
        var files = ArchiveLayout.EnumerateFiles(root)
            .Where(f => IsFixable(f.Name))
            .ToList();

        var found = new List<RotatedPicture>();
        var gate = new object();
        int done = 0;
        long lastReport = 0;
        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = maxDegreeOfParallelism };
        Parallel.For(0, files.Count, options, i =>
        {
            var file = files[i];
            var relative = Path.GetRelativePath(root, file.FullName);
            try
            {
                if (ReadOrientation(file.FullName) is var (orientation, w, h) && orientation is >= 2 and <= 8)
                {
                    var picture = new RotatedPicture(relative, orientation, w, h, file.Length, file.LastWriteTime);
                    lock (gate) found.Add(picture);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Kann {relative} nicht lesen: {ex.Message}");
            }

            var finished = Interlocked.Increment(ref done);
            if (progress == null) return;
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref lastReport);
            // One thread reports at a time, at most every 150 ms; the final report follows the loop.
            if (now - last > 150 && Interlocked.CompareExchange(ref lastReport, now, last) == last)
            {
                int count;
                lock (gate) count = found.Count;
                progress(new OrientationScanProgress(files.Count, finished, count, relative));
            }
        });

        found.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
        progress?.Invoke(new OrientationScanProgress(files.Count, files.Count, found.Count, null));
        return found;
    }

    /// <summary>EXIF orientation (1 if missing) and the stored pixel size, or null if the file is no readable JPEG.</summary>
    public static (int Orientation, int Width, int Height)? ReadOrientation(string path)
    {
        IReadOnlyList<MetadataExtractor.Directory> dirs;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            dirs = JpegMetadataReader.ReadMetadata(stream, [new JpegReader(), new ExifReader()]);
        }
        catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException)
        {
            return null; // not a JPEG after all, or broken
        }

        int orientation = 1;
        var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
        if (ifd0 != null && ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out var o)) orientation = o;

        var jpeg = dirs.OfType<JpegDirectory>().FirstOrDefault();
        int w = 0, h = 0;
        if (jpeg != null)
        {
            jpeg.TryGetInt32(JpegDirectory.TagImageWidth, out w);
            jpeg.TryGetInt32(JpegDirectory.TagImageHeight, out h);
        }
        return (orientation, w, h);
    }

    /// <summary>
    /// Turns the picture's pixels upright and sets its orientation tag to 1. Windows Imaging rotates JPEGs without
    /// re-compressing when the size is a multiple of the block size (true for camera pictures); otherwise it
    /// re-encodes at high quality. The file is written to a temporary file next to it and only then replaces it;
    /// its dates are kept. The CRC index gets the new CRC and remembers the old one, so sync does not copy the
    /// phone's original again.
    /// </summary>
    public static OrientationFixResult Fix(string root, string relativePath, CrcIndex index, bool allowReencode = true)
    {
        var path = Path.Combine(root, relativePath);
        var info = new FileInfo(path);
        var created = info.CreationTimeUtc;
        var modified = info.LastWriteTimeUtc;
        var attributes = info.Attributes;
        var original = File.ReadAllBytes(path);

        var oldCrc = index.TryGet(relativePath, original.LongLength, modified, out var cached)
            ? cached
            : CrcIndex.Format(Crc32.HashToUInt32(original));

        var (rotated, lossless) = Rotate(original, allowReencode);

        var dir = Path.GetDirectoryName(path)!;
        var tmp = Path.Combine(dir, $".{Guid.NewGuid():N}.icrotate");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(rotated);
                fs.Flush(flushToDisk: true);
            }
            File.SetAttributes(tmp, FileAttributes.Hidden);

            // Check the new file before it replaces the original.
            if (ReadOrientation(tmp) is not (1, > 0, > 0))
                throw new InvalidDataException("Die gedrehte Datei ist nicht lesbar.");

            File.Move(tmp, path, overwrite: true);
            File.SetAttributes(path, attributes & ~FileAttributes.Hidden);
            File.SetCreationTimeUtc(path, created);
            File.SetLastWriteTimeUtc(path, modified);
        }
        finally
        {
            try { if (File.Exists(tmp)) { File.SetAttributes(tmp, FileAttributes.Normal); File.Delete(tmp); } } catch { }
        }

        var newInfo = new FileInfo(path);
        var newCrc = CrcIndex.Format(Crc32.HashToUInt32(rotated));
        index.SetRewritten(relativePath, oldCrc, original.LongLength, newInfo.Length, newInfo.LastWriteTimeUtc, newCrc);
        index.Save();
        return new OrientationFixResult(relativePath, oldCrc, original.LongLength, newCrc, newInfo.Length, lossless);
    }

    /// <summary>Turns JPEG bytes upright by their EXIF orientation. 90° and 180° turns of pictures whose size is a
    /// multiple of 16 pixels are done on the compressed data (no quality loss); the result is compared with the
    /// expected picture, and anything else is decoded, turned and saved again at quality 95.
    /// Returns the new bytes and whether the turn was lossless.</summary>
    /// <param name="allowReencode">False: throw <see cref="LosslessNotPossibleException"/> instead of re-compressing.</param>
    public static (byte[] Data, bool Lossless) Rotate(byte[] jpeg, bool allowReencode = true)
    {
        using var input = new MemoryStream(jpeg, writable: false);
        // No caching and no conversion: only then can Windows Imaging transform the compressed data directly.
        var decoder = new JpegBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        if (frame.Metadata is not BitmapMetadata sourceMeta)
            throw new InvalidDataException("Keine EXIF-Daten.");

        int orientation = sourceMeta.ContainsQuery(OrientationQuery) ? Convert.ToInt32(sourceMeta.GetQuery(OrientationQuery)) : 1;
        if (orientation is < 2 or > 8)
            throw new InvalidOperationException("Das Bild ist schon aufrecht.");
        bool swap = orientation >= 5;

        var meta = sourceMeta.Clone();
        meta.SetQuery(OrientationQuery, (ushort)1);
        if (swap && meta.ContainsQuery(ExifWidthQuery) && meta.ContainsQuery(ExifHeightQuery))
        {
            var w = meta.GetQuery(ExifWidthQuery);
            var h = meta.GetQuery(ExifHeightQuery);
            meta.SetQuery(ExifWidthQuery, h);
            meta.SetQuery(ExifHeightQuery, w);
        }

        // The small preview Explorer shows must be turned too, or it stays sideways. Saved again it can grow past
        // the 64 KB the EXIF block may hold ("too much metadata"), so a 160 px preview is the fallback. Leaving the
        // preview out is no option: Windows then keeps the old, sideways one.
        BitmapSource?[] thumbnails = frame.Thumbnail is { } t
            ? [Upright(t, orientation), Upright(Shrink(t, 160), orientation)]
            : [null];

        // What the picture must look like afterwards.
        var full = BitmapFrame.Create(new MemoryStream(jpeg, writable: false),
            BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        var expected = Upright(full, orientation);

        if (orientation is 3 or 6 or 8 && frame.PixelWidth % 16 == 0 && frame.PixelHeight % 16 == 0)
        {
            try
            {
                var data = Encode(thumbnails, thumbnail =>
                {
                    var encoder = new JpegBitmapEncoder
                    {
                        // Setting a quality level would force re-compression.
                        Rotation = orientation switch { 3 => Rotation.Rotate180, 6 => Rotation.Rotate90, _ => Rotation.Rotate270 },
                    };
                    encoder.Frames.Add(BitmapFrame.Create(frame, thumbnail, meta, frame.ColorContexts));
                    return encoder;
                });
                var result = BitmapFrame.Create(new MemoryStream(data, writable: false),
                    BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
                if (MaxDifference(expected, result) <= 4) // rounding of the inverse DCT only
                    return (data, true);
            }
            catch (Exception ex) when (ex is IOException or FormatException or ArithmeticException or InvalidOperationException
                or System.Runtime.InteropServices.COMException or NotSupportedException)
            {
                // fall back to re-compressing
            }
        }

        if (!allowReencode)
            throw new LosslessNotPossibleException();

        return (Encode(thumbnails, thumbnail =>
        {
            var reencoder = new JpegBitmapEncoder { QualityLevel = 95 };
            reencoder.Frames.Add(BitmapFrame.Create(expected, thumbnail, meta, frame.ColorContexts));
            return reencoder;
        }), false);
    }

    /// <summary>Saves with the first preview that fits: the full-size one, then the smaller one.</summary>
    private static byte[] Encode(BitmapSource?[] thumbnails, Func<BitmapSource?, BitmapEncoder> create)
    {
        for (int i = 0; ; i++)
        {
            try
            {
                using var output = new MemoryStream();
                create(thumbnails[i]).Save(output);
                return output.ToArray();
            }
            catch (Exception ex) when (IsTooMuchMetadata(ex) && i < thumbnails.Length - 1) { }
        }
    }

    /// <summary>How WIC reports metadata that no longer fits in the EXIF block: as a broken file or as an overflow.</summary>
    private static bool IsTooMuchMetadata(Exception ex) => ex is FileFormatException or OverflowException;

    /// <summary>The preview scaled so its longer side is at most <paramref name="max"/> pixels.</summary>
    private static BitmapSource Shrink(BitmapSource source, int max)
    {
        double scale = Math.Min(1.0, (double)max / Math.Max(source.PixelWidth, source.PixelHeight));
        var small = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        small.Freeze();
        return small;
    }

    /// <summary>The picture turned (and mirrored) the way its EXIF orientation says.</summary>
    private static BitmapSource Upright(BitmapSource source, int orientation)
    {
        var m = Matrix.Identity;
        switch (orientation)
        {
            case 2: m.Scale(-1, 1); break;
            case 3: m.Rotate(180); break;
            case 4: m.Scale(1, -1); break;
            case 5: m.Rotate(90); m.Scale(-1, 1); break;
            case 6: m.Rotate(90); break;
            case 7: m.Rotate(90); m.Scale(1, -1); break;
            case 8: m.Rotate(270); break;
        }
        var turned = new TransformedBitmap(source, new MatrixTransform(m));
        turned.Freeze();
        return turned;
    }

    /// <summary>Largest difference of one colour channel between two pictures; int.MaxValue if the sizes differ.</summary>
    private static int MaxDifference(BitmapSource a, BitmapSource b)
    {
        if (a.PixelWidth != b.PixelWidth || a.PixelHeight != b.PixelHeight) return int.MaxValue;
        var pa = Pixels(a);
        var pb = Pixels(b);
        int max = 0;
        for (int i = 0; i < pa.Length; i++)
        {
            int d = Math.Abs(pa[i] - pb[i]);
            if (d > max) max = d;
        }
        return max;
    }

    private static byte[] Pixels(BitmapSource source)
    {
        var bgr = source.Format == PixelFormats.Bgr24 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0);
        var stride = bgr.PixelWidth * 3;
        var pixels = new byte[stride * bgr.PixelHeight];
        bgr.CopyPixels(pixels, stride, 0);
        return pixels;
    }
}

/// <summary>The picture can only be turned by re-compressing it, which the caller did not allow.</summary>
public sealed class LosslessNotPossibleException()
    : InvalidOperationException("Nicht verlustfrei drehbar; nur mit Neu-Komprimieren.");
