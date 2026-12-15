using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageCommander.Logic.Alignment;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Import;
using ImageCommander.Logic.Recognition.Faces;

namespace ImageCommander.Logic.Tests;

public sealed class OrientationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ic-tests", Guid.NewGuid().ToString("N"));

    public OrientationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    /// <summary>A 64×32 JPEG with four differently coloured blocks, so every turn and flip looks different.</summary>
    internal static byte[] MakeJpeg(int orientation, int width = 64, int height = 32)
    {
        var pixels = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 3;
                bool right = x >= width / 2, bottom = y >= height / 2;
                (pixels[i], pixels[i + 1], pixels[i + 2]) = (right, bottom) switch
                {
                    (false, false) => ((byte)255, (byte)0, (byte)0),
                    (true, false) => ((byte)0, (byte)255, (byte)0),
                    (false, true) => ((byte)0, (byte)0, (byte)255),
                    _ => ((byte)255, (byte)255, (byte)255),
                };
            }
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, width * 3);
        var meta = new BitmapMetadata("jpg");
        meta.SetQuery("/app1/ifd/{ushort=274}", (ushort)orientation);
        var encoder = new JpegBitmapEncoder { QualityLevel = 100 };
        encoder.Frames.Add(BitmapFrame.Create(source, null, meta, null));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static BgrImage DecodeRaw(byte[] jpeg) => BgrImage.Decode(jpeg, 10_000).Oriented(1);

    private static (int Max, double Mean) Difference(BgrImage a, BgrImage b)
    {
        Assert.Equal((a.Width, a.Height), (b.Width, b.Height));
        int max = 0;
        long sum = 0;
        for (int i = 0; i < a.Pixels.Length; i++)
        {
            int d = Math.Abs(a.Pixels[i] - b.Pixels[i]);
            max = Math.Max(max, d);
            sum += d;
        }
        return (max, (double)sum / a.Pixels.Length);
    }

    [Theory]
    // 90°/180° turns of sizes divisible by 16 are lossless
    [InlineData(3, 64, 32, true)] [InlineData(6, 64, 32, true)] [InlineData(8, 64, 32, true)]
    // mirrored ones, and sizes like 4000x3000 (3000 is not divisible by 16), are re-compressed
    [InlineData(2, 64, 32, false)] [InlineData(4, 64, 32, false)] [InlineData(5, 64, 32, false)] [InlineData(7, 64, 32, false)]
    [InlineData(6, 64, 40, false)] [InlineData(3, 72, 40, false)] [InlineData(2, 72, 40, false)] [InlineData(7, 72, 40, false)]
    public void Rotate_gives_the_picture_viewers_show_and_clears_the_tag(int orientation, int width, int height, bool lossless)
    {
        var original = MakeJpeg(orientation, width, height);
        var expected = BgrImage.Decode(original, 10_000); // decoded and turned by its tag, as viewers do

        var (rotated, wasLossless) = Orientation.Rotate(original);

        var path = Path.Combine(_root, "r.jpg");
        File.WriteAllBytes(path, rotated);
        Assert.Equal(1, Orientation.ReadOrientation(path)!.Value.Orientation);
        var (max, mean) = Difference(expected, BgrImage.Decode(rotated, 10_000));
        Assert.Equal(lossless, wasLossless);
        if (lossless) Assert.True(max <= 4, $"max difference {max}");
        else Assert.True(mean < 4, $"mean difference {mean}");
    }

    [Fact]
    public void Lossless_only_leaves_a_picture_alone_that_would_need_recompressing()
    {
        var relative = @"Photos\2025\b.jpg";
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var original = MakeJpeg(6, 64, 40); // 40 is not a multiple of 16
        File.WriteAllBytes(path, original);
        var index = CrcIndex.LoadUnshared(_root);

        Assert.Throws<LosslessNotPossibleException>(() => Orientation.Fix(_root, relative, index, allowReencode: false));

        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(_root, "*.icrotate", SearchOption.AllDirectories));
    }

    [Fact]
    public void Scan_lists_only_pictures_that_are_not_upright()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Photos", "2025"));
        File.WriteAllBytes(Path.Combine(_root, "Photos", "2025", "up.jpg"), MakeJpeg(1));
        File.WriteAllBytes(Path.Combine(_root, "Photos", "2025", "side.jpg"), MakeJpeg(6));
        File.WriteAllBytes(Path.Combine(_root, "Photos", "2025", "noexif.jpg"), [1, 2, 3]);

        var found = Orientation.Scan(_root);

        var one = Assert.Single(found);
        Assert.Equal(@"Photos\2025\side.jpg", one.RelativePath);
        Assert.Equal(6, one.Orientation);
    }

    [Fact]
    public void Fix_keeps_the_old_crc_so_sync_skips_the_phone_original()
    {
        var relative = @"Photos\2025\20250101_120000.jpg";
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var original = MakeJpeg(6);
        File.WriteAllBytes(path, original);
        var stamp = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, stamp);

        var index = CrcIndex.LoadUnshared(_root);
        var result = Orientation.Fix(_root, relative, index);

        Assert.NotEqual(result.OldCrc, result.NewCrc);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        Assert.Empty(Orientation.Scan(_root));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.icrotate", SearchOption.AllDirectories));

        // Stored in the JSON file: the new CRC, and the phone's content still points at the rotated file.
        var reloaded = CrcIndex.LoadUnshared(_root);
        var info = new FileInfo(path);
        Assert.True(reloaded.TryGet(relative, info.Length, info.LastWriteTimeUtc, out var crc));
        Assert.Equal(result.NewCrc, crc);
        Assert.Equal([relative], reloaded.FindByContent(result.OldCrc, original.Length));
        Assert.Equal(original.Length, reloaded.OriginalSizeOf(relative));

        // The phone still has the original, once under the same name and once under another name
        // (e.g. a second phone); a fresh import history, so only the archive can tell they are known.
        var phone = new FakePhone();
        phone.AddData(@"DCIM\Camera\20250101_120000.jpg", original, stamp);
        phone.AddData(@"DCIM\Camera\copy_of_it.jpg", original, stamp);
        var import = new PhoneImporter { RetryDelay = TimeSpan.Zero, ReserveBytes = 0 }.Run(phone,
            new ImportOptions { DestinationRoot = _root, CrcIndex = reloaded }, new ImportLedger());

        Assert.Equal(0, import.FilesCopied);
        Assert.Equal(2, import.FilesAlreadyPresent);
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "Photos", "2025")));
    }

    [Fact]
    public void A_later_rescan_keeps_the_original_crc()
    {
        var relative = @"Photos\2025\a.jpg";
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var original = MakeJpeg(8);
        File.WriteAllBytes(path, original);
        var index = CrcIndex.LoadUnshared(_root);
        var result = Orientation.Fix(_root, relative, index);

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow); // e.g. touched by another program: CRC is computed again
        DuplicateScanner.Scan(index, includeVideos: false);

        Assert.Equal([relative], index.FindByContent(result.OldCrc, original.Length));
    }
}
