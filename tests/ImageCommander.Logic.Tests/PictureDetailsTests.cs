using ImageCommander.Logic.Alignment;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Faces;
using ImageCommander.Logic.Recognition.Quality;
using Microsoft.Data.Sqlite;

namespace ImageCommander.Logic.Tests;

public sealed class PictureDetailsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ic-tests", Guid.NewGuid().ToString("N"));

    public PictureDetailsTests() => Directory.CreateDirectory(_root);

    private string WriteJpeg(string relative, int width, int height)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new BgrImage(width, height).ToJpeg(80));
        File.SetLastWriteTime(path, new DateTime(2024, 5, 1, 12, 0, 0));
        return path;
    }

    private PhotoIndex Index() => new(Path.Combine(_root, PhotoIndex.FileName));

    [Fact]
    public void Reads_resolution_and_size_of_a_picture()
    {
        var path = WriteJpeg(@"Photos\2024\a.jpg", 40, 30);

        var details = PictureDetails.Read(path);

        Assert.Equal((40, 30), (details.Width, details.Height));
        Assert.Equal(new FileInfo(path).Length, details.FileSize);
        Assert.Null(details.Camera);
        Assert.Null(details.Duration);
        Assert.StartsWith("40 × 30 (", details.ResolutionText);
    }

    [Fact]
    public void Unreadable_file_still_gives_its_size()
    {
        var path = Path.Combine(_root, "x.jpg");
        File.WriteAllText(path, "not a picture");

        var details = PictureDetails.Read(path);

        Assert.Equal((null, null, 13L), (details.Width, details.Height, details.FileSize));
        Assert.Null(details.ResolutionText);
    }

    [Theory]
    [InlineData(1 / 120.0, "1/120 s")]
    [InlineData(1 / 17.0, "1/17 s")]
    [InlineData(2.0, "2 s")]
    public void Exposure_time_reads_like_on_a_camera(double seconds, string expected) =>
        Assert.Equal(expected, PictureDetails.ExposureTime(seconds));

    [Fact]
    public void Analysis_stores_the_details_and_search_returns_them()
    {
        WriteJpeg(@"Photos\2024\a.jpg", 64, 48);
        var index = Index();

        PhotoIndexer.Run(index, _root, false, null);
        var hit = Assert.Single(index.Search(new PhotoQuery()).Hits);

        Assert.NotNull(hit.Details);
        Assert.Equal((64, 48), (hit.Details.Width, hit.Details.Height));
        Assert.Equal(new FileInfo(Path.Combine(_root, @"Photos\2024\a.jpg")).Length, hit.Details.FileSize);
    }

    [Fact]
    public void Reread_all_reads_unchanged_files_again_and_keeps_their_content_key()
    {
        WriteJpeg(@"Photos\2024\a.jpg", 64, 48);
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        QualityIndexer.Run(index, _root, new FixedQuality(), CrcIndex.LoadUnshared(_root));

        var normal = PhotoIndexer.Run(index, _root, false, null);
        var all = PhotoIndexer.Run(index, _root, false, null, rereadAll: true);

        Assert.Equal((0, 1), (normal.Read, normal.Unchanged));
        Assert.Equal((1, 0), (all.Read, all.Unchanged));
        var hit = index.Search(new PhotoQuery()).Hits.Single();
        Assert.Equal(64, hit.Details?.Width);
        Assert.Equal(7.5f, hit.Aesthetic); // the rating still belongs to the picture
    }

    private sealed class FixedQuality : IQualityAnalyzer
    {
        public QualityResult Analyze(byte[] fileContent) => new(7.5f, 1000f);
    }

    [Fact]
    public void Orientation_and_all_exif_tags_are_read()
    {
        var path = Path.Combine(_root, "turned.jpg");
        File.WriteAllBytes(path, OrientationTests.MakeJpeg(6, 64, 32));

        var details = PictureDetails.Read(path);

        Assert.Equal(6, details.Orientation);
        Assert.Equal((32, 64), (details.Width, details.Height)); // stored lying, shown upright
        Assert.NotNull(details.OrientationText);
        Assert.Contains(details.ExifLines(), l => l.Contains("Orientation"));
    }

    [Fact]
    public void Turning_a_picture_upright_updates_its_details_and_keeps_its_rating()
    {
        var relative = @"Photos\2024\turned.jpg";
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, OrientationTests.MakeJpeg(6, 64, 32));
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        QualityIndexer.Run(index, _root, new FixedQuality(), CrcIndex.LoadUnshared(_root));
        Assert.Equal(6, index.Search(new PhotoQuery()).Hits.Single().Details?.Orientation);

        var crcs = CrcIndex.LoadUnshared(_root);
        var fix = Orientation.Fix(_root, relative, crcs);
        index.ContentRewritten(relative, fix.OldCrc, fix.OldSize, fix.NewCrc, fix.NewSize,
            File.GetLastWriteTimeUtc(path), PictureDetails.Read(path));

        var hit = index.Search(new PhotoQuery()).Hits.Single();
        Assert.Equal(1, hit.Details?.Orientation);
        Assert.Equal((32, 64), (hit.Details?.Width, hit.Details?.Height)); // pixels now stored upright
        Assert.Equal(7.5f, hit.Aesthetic);
        Assert.Equal(0, PhotoIndexer.Run(index, _root, false, null).Read); // nothing left to read again
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
