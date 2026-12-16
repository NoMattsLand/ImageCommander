using System.IO.Compression;
using System.Text;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Faces;
using ImageCommander.Logic.Recognition.Quality;

namespace ImageCommander.Logic.Tests;

/// <summary>Stands in for the models: the picture content "score7 sharp" gets aesthetic 7 and a sharp picture,
/// "blurry" a sharpness below the threshold, "broken" cannot be decoded.</summary>
internal sealed class FakeQuality : IQualityAnalyzer
{
    public int Calls;

    public QualityResult Analyze(byte[] fileContent)
    {
        Interlocked.Increment(ref Calls);
        var text = Encoding.ASCII.GetString(fileContent);
        if (text.StartsWith("broken")) throw new NotSupportedException("no codec");
        var score = text.Split(' ').First(t => t.StartsWith("score"))["score".Length..];
        return new QualityResult(float.Parse(score, System.Globalization.CultureInfo.InvariantCulture),
            text.Contains("blurry") ? PictureQuality.BlurThreshold / 2 : PictureQuality.BlurThreshold * 10);
    }
}

public sealed class QualityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ic-tests", Guid.NewGuid().ToString("N"));

    public QualityTests() => Directory.CreateDirectory(_root);

    private void Write(string relative, string content, DateTime? time = null)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTime(path, time ?? new DateTime(2024, 5, 1, 12, 0, 0));
    }

    private PhotoIndex Index() => new(Path.Combine(_root, PhotoIndex.FileName));

    // ---- sharpness ----------------------------------------------------------------------------

    private static BgrImage Checkerboard(int size, int cell)
    {
        var image = new BgrImage(size, size);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                byte v = (x / cell + y / cell) % 2 == 0 ? (byte)220 : (byte)30;
                int i = (y * size + x) * 3;
                image.Pixels[i] = image.Pixels[i + 1] = image.Pixels[i + 2] = v;
            }
        return image;
    }

    [Fact]
    public void Blurring_lowers_the_sharpness_and_a_flat_picture_has_none()
    {
        var sharp = Checkerboard(256, 8);
        var blurred = sharp.Resized(32, 32).Resized(256, 256); // detail lost, enlarged again
        var flat = new BgrImage(256, 256);

        Assert.True(Sharpness.Measure(sharp) > PictureQuality.BlurThreshold);
        Assert.True(Sharpness.Measure(blurred) < Sharpness.Measure(sharp) / 5);
        Assert.Equal(0, Sharpness.Measure(flat));
    }

    [Fact]
    public void A_sharp_subject_before_a_blurred_background_counts_as_sharp()
    {
        var image = new BgrImage(256, 256); // flat everywhere ...
        var detail = Checkerboard(256, 4);
        for (int y = 64; y < 128; y++) // ... except two tiles in the middle
            Array.Copy(detail.Pixels, (y * 256 + 64) * 3, image.Pixels, (y * 256 + 64) * 3, 128 * 3);

        Assert.True(Sharpness.Measure(image) > PictureQuality.BlurThreshold);
    }

    // ---- model files --------------------------------------------------------------------------

    [Fact]
    public void Linear_head_is_read_from_the_raw_tensors_of_a_pytorch_file()
    {
        var weights = Enumerable.Range(0, AestheticScorer.Dimensions).Select(i => i / 1000f).ToArray();
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, byte[] data)
            {
                using var s = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                s.Write(data);
            }
            Add("archive/data.pkl", Encoding.ASCII.GetBytes("pickle that must not run"));
            Add("archive/data/1", BitConverter.GetBytes(4.25f));
            Add("archive/data/0", weights.SelectMany(BitConverter.GetBytes).ToArray());
            Add("archive/version", Encoding.ASCII.GetBytes("3\n"));
        }
        file.Position = 0;

        var (w, b) = AestheticScorer.ReadLinearHead(file);

        Assert.Equal(weights, w);
        Assert.Equal(4.25f, b);
    }

    [Fact]
    public void Git_blob_id_matches_git()
    {
        // git hash-object of a file containing "hello\n"
        Assert.Equal("ce013625030ba8dba906f756967f9e9ca394464a", QualityModels.GitBlobSha1(Encoding.ASCII.GetBytes("hello\n")));
    }

    [Fact]
    public void Preprocessing_crops_the_centre_and_normalises_like_clip()
    {
        var image = new BgrImage(448, 224);
        for (int y = 0; y < 224; y++)
            for (int x = 112; x < 336; x++)
                image.Pixels[(y * 448 + x) * 3 + 2] = 255; // red square in the middle, black sides

        var tensor = AestheticScorer.Preprocess(image);

        Assert.Equal([1, 3, 224, 224], tensor.Dimensions.ToArray());
        Assert.Equal((1 - 0.48145466f) / 0.26862954f, tensor[0, 0, 100, 100], 3); // red channel, inside the crop
        Assert.Equal((0 - 0.4578275f) / 0.26130258f, tensor[0, 1, 100, 100], 3);
    }

    // ---- rating and filtering -----------------------------------------------------------------

    [Fact]
    public void Each_picture_content_is_rated_once_and_unreadable_ones_are_not_retried()
    {
        Write(@"Photos\2024\a.jpg", "score6");
        Write(@"Photos\2024\copy of a.jpg", "score6");
        Write(@"Photos\2024\b.jpg", "score4");
        Write(@"Photos\2024\c.jpg", "broken");
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        var analyzer = new FakeQuality();

        var first = QualityIndexer.Run(index, _root, analyzer, parallelism: 2);
        var second = QualityIndexer.Run(index, _root, analyzer);

        Assert.True(first.Completed);
        Assert.Equal((4, 2, 1, 1), (first.Pictures, first.Rated, first.AlreadyRated, first.Unreadable));
        Assert.Equal((0, 4), (second.Rated, second.AlreadyRated));
        Assert.Equal(3, analyzer.Calls);
        Assert.Equal((4, 3, 0), (index.QualityStatistics().Pictures, index.QualityStatistics().Rated, index.QualityStatistics().Blurry));
    }

    [Fact]
    public void Quality_filter_keeps_the_best_sharp_pictures_and_best_first_sorts_by_score()
    {
        // ten sharp pictures scored 1..10, one blurry with the top score, one not rated (written later)
        for (int i = 1; i <= 10; i++) Write($@"Photos\2024\p{i:00}.jpg", $"score{i}", new DateTime(2024, 5, i));
        Write(@"Photos\2024\shaky.jpg", "score9.5 blurry", new DateTime(2024, 5, 20));
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        QualityIndexer.Run(index, _root, new FakeQuality());
        Write(@"Photos\2024\new.jpg", "score8", new DateTime(2024, 5, 25));
        PhotoIndexer.Run(index, _root, false, null);

        string[] Names(PhotoQuery q) => index.Search(q).Hits.Select(h => Path.GetFileNameWithoutExtension(h.RelativePath)).ToArray();

        // 30 % of the 10 sharp ones: 3 pictures; 10 %: 1 picture
        Assert.Equal(["p10", "p09", "p08"], Names(new PhotoQuery(Quality: QualityLevel.Good)));
        Assert.Equal(["p10"], Names(new PhotoQuery(Quality: QualityLevel.Best)));
        Assert.Empty(Names(new PhotoQuery(Quality: QualityLevel.Best, From: new DateTime(2023, 1, 1), To: new DateTime(2023, 12, 31))));

        var best = Names(new PhotoQuery(BestFirst: true));
        Assert.Equal(["p10", "p09", "p08"], best.Take(3));
        Assert.Equal("shaky", best[^2]); // blurry behind every sharp one
        Assert.Equal("new", best[^1]);   // not rated last

        var hit = index.Search(new PhotoQuery(Quality: QualityLevel.Best)).Hits.Single();
        Assert.Equal(10f, hit.Aesthetic);
        Assert.True(hit.Sharpness >= PictureQuality.BlurThreshold);
    }

    [Fact]
    public void Star_filter_keeps_pictures_rated_at_least_the_chosen_stars()
    {
        for (int i = 1; i <= 10; i++) Write($@"Photos\2024\p{i:00}.jpg", $"score{i}", new DateTime(2024, 5, i));
        Write(@"Photos\2024\shaky.jpg", "score9.5 blurry", new DateTime(2024, 5, 20));
        Write(@"Photos\2024\unrated.jpg", "x", new DateTime(2024, 5, 21));
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        QualityIndexer.Run(index, _root, new FakeQuality());
        Write(@"Photos\2024\unrated.jpg", "score10", new DateTime(2024, 5, 22)); // changed after rating: not rated
        PhotoIndexer.Run(index, _root, false, null);

        string[] Names(int stars) => index.Search(new PhotoQuery(MinStars: stars)).Hits
            .Select(h => Path.GetFileNameWithoutExtension(h.RelativePath)).Order().ToArray();

        Assert.Equal(["p08", "p09", "p10", "shaky"], Names(8)); // the score alone: blurry ones too
        Assert.Equal(["p10"], Names(10));
        Assert.Equal(12, index.Search(new PhotoQuery(MinStars: 0)).Total);
    }

    // ---- time, place and rating in one pass -------------------------------------------------

    private AnalysisResult Analyze(PhotoIndex index, FakeQuality quality, bool time = true, bool rating = true, bool all = false) =>
        ArchiveAnalyzer.Run(index, _root, new AnalysisOptions(time, rating, all), analyzer: quality,
            crcIndex: CrcIndex.LoadUnshared(_root), parallelism: 3);

    [Fact]
    public void One_pass_indexes_and_rates_new_pictures_and_rates_copies_once()
    {
        Write(@"Photos\2024\a.jpg", "score7");
        Write(@"Photos\2024\b.jpg", "score3 blurry");
        Write(@"Photos\2025\copy of a.jpg", "score7");
        var index = Index();
        var quality = new FakeQuality();

        var first = Analyze(index, quality);

        Assert.True(first.Completed);
        Assert.Equal((3, 3, 2, 1), (first.Files, first.Read, first.Rated, first.AlreadyRated));
        Assert.Equal(2, quality.Calls);
        Assert.Equal(2, index.Search(new PhotoQuery(MinStars: 7)).Total); // a and its copy

        var second = Analyze(index, quality);
        Assert.Equal((0, 3, 0), (second.Read, second.Unchanged, second.Rated));
        Assert.Equal(2, quality.Calls);
    }

    [Fact]
    public void Time_and_place_alone_rates_nothing_and_rating_alone_also_indexes_new_pictures()
    {
        Write(@"Photos\2024\a.jpg", "score7");
        var index = Index();
        var quality = new FakeQuality();

        var timeOnly = Analyze(index, quality, rating: false);
        Write(@"Photos\2024\new.jpg", "score9");
        var ratingOnly = Analyze(index, quality, time: false);

        Assert.Equal((1, 0), (timeOnly.Read, timeOnly.Rated));
        Assert.Equal((1, 2), (ratingOnly.Read, ratingOnly.Rated)); // new.jpg read once, for index and rating
        Assert.Equal(2, index.Search(new PhotoQuery()).Total);
        Assert.Equal(2, index.Search(new PhotoQuery(MinStars: 7)).Total);
        Assert.Equal(2, quality.Calls);
    }

    [Fact]
    public void A_changed_picture_is_read_and_rated_again_in_one_pass()
    {
        Write(@"Photos\2024\a.jpg", "score4");
        var index = Index();
        var quality = new FakeQuality();
        Analyze(index, quality);

        Write(@"Photos\2024\a.jpg", "score8", new DateTime(2024, 6, 1));
        var again = Analyze(index, quality);
        var all = Analyze(index, quality, all: true);

        Assert.Equal((1, 1), (again.Read, again.Rated));
        Assert.Equal(8f, index.Search(new PhotoQuery()).Hits.Single().Aesthetic);
        Assert.Equal((1, 0), (all.Read, all.Rated)); // read again, but its content is rated already
        Assert.Equal(2, quality.Calls);
    }

    [Fact]
    public void Nothing_is_good_before_anything_is_rated()
    {
        Write(@"Photos\2024\a.jpg", "score6");
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);

        Assert.Equal(0, index.Search(new PhotoQuery(Quality: QualityLevel.Good)).Total);
        Assert.Equal(1, index.Search(new PhotoQuery()).Total);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
