using System.Text;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Faces;
using ImageCommander.Logic.Recognition.Quality;
using ImageCommander.Logic.Recognition.Similar;

namespace ImageCommander.Logic.Tests;

/// <summary>Stands in for the models: content "score6 motif3" gets aesthetic 6, and hash and embedding of motif 3,
/// so pictures with the same motif number look alike.</summary>
internal sealed class FakeSimilarQuality : IQualityAnalyzer
{
    public int Calls;

    public QualityResult Analyze(byte[] fileContent)
    {
        Interlocked.Increment(ref Calls);
        var text = Encoding.ASCII.GetString(fileContent);
        float score = float.Parse(text.Split(' ').First(t => t.StartsWith("score"))["score".Length..],
            System.Globalization.CultureInfo.InvariantCulture);
        int motif = int.Parse(text.Split(' ').First(t => t.StartsWith("motif"))["motif".Length..]);
        return new QualityResult(score, PictureQuality.BlurThreshold * 10, SimilarityTests.Direction(motif), SimilarityTests.HashOf(motif));
    }
}

public sealed class SimilarityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ic-tests", Guid.NewGuid().ToString("N"));

    public SimilarityTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>A unit vector per motif: unrelated motifs are orthogonal (cosine 0).</summary>
    internal static float[] Direction(int motif, float tilt = 0)
    {
        var v = new float[AestheticScorer.Dimensions];
        v[motif] = 1;
        v[motif + 100] = tilt; // a little of something else: the same scene, framed differently
        FaceEmbedder.Normalize(v);
        return v;
    }

    /// <summary>Hashes of different motifs differ in about half their bits.</summary>
    internal static ulong HashOf(int motif) => (ulong)new Random(motif).NextInt64() ^ ((ulong)motif << 60);

    private static readonly DateTime T0 = new(2024, 7, 14, 15, 0, 0);

    private static SimilarityItem Item(string name, double seconds, ulong hash, float[]? embedding = null,
        DateSource source = DateSource.Exif, float? aesthetic = 5, float sharpness = 1000, double? lat = null, double? lon = null,
        string? crc = null) =>
        new(name, crc ?? name, 100, T0.AddSeconds(seconds), source, lat, lon, null, hash, embedding, aesthetic, sharpness);

    // ---- difference hash ------------------------------------------------------------------------

    private static BgrImage Gradient(int w, int h, int seed)
    {
        var rnd = new Random(seed);
        var image = new BgrImage(w, h);
        // a few big blobs, so the picture has structure at the 9×8 scale
        var blobs = Enumerable.Range(0, 6).Select(_ => (X: rnd.Next(w), Y: rnd.Next(h), R: rnd.Next(w / 6, w / 2), V: rnd.Next(256))).ToList();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double v = 128;
                foreach (var b in blobs)
                {
                    double d = Math.Sqrt((x - b.X) * (x - b.X) + (y - b.Y) * (y - b.Y));
                    if (d < b.R) v = v * 0.5 + b.V * 0.5;
                }
                int i = (y * w + x) * 3;
                image.Pixels[i] = image.Pixels[i + 1] = image.Pixels[i + 2] = (byte)v;
            }
        return image;
    }

    [Fact]
    public void Hash_stays_close_when_a_picture_is_scaled_or_recompressed_and_differs_for_another_picture()
    {
        var picture = Gradient(640, 480, 1);
        var smaller = picture.Resized(200, 150);
        var recompressed = BgrImage.Decode(picture.ToJpeg(quality: 40), 1024);
        var other = Gradient(640, 480, 2);

        ulong h = PerceptualHash.Compute(picture);
        Assert.True(PerceptualHash.Distance(h, PerceptualHash.Compute(smaller)) <= 4);
        Assert.True(PerceptualHash.Distance(h, PerceptualHash.Compute(recompressed)) <= 4);
        Assert.True(PerceptualHash.Distance(h, PerceptualHash.Compute(other)) > 14);
    }

    [Fact]
    public void Embeddings_survive_storage_as_16_bit_floats()
    {
        var v = Direction(3, tilt: 0.3f);
        var back = EmbeddingCodec.FromBytes(EmbeddingCodec.ToBytes(v));
        Assert.Equal(AestheticScorer.Dimensions * 2, EmbeddingCodec.ToBytes(v).Length);
        Assert.True(SimilarPictures.Cosine(v, back) > 0.9999f);
    }

    // ---- series ---------------------------------------------------------------------------------

    [Fact]
    public void Pictures_taken_close_together_that_look_alike_form_a_series()
    {
        var items = new[]
        {
            Item("burst1.jpg", 0, HashOf(1), Direction(1)),
            Item("burst2.jpg", 2, HashOf(1) ^ 0b111),                      // 3 bits off: a burst shot
            Item("burst3.jpg", 4, HashOf(1) ^ 0b1111),
            Item("reframed.jpg", 60, HashOf(9), Direction(1, 0.25f)),       // other hash, same scene by content
            Item("anchor.jpg", 30, HashOf(8), Direction(1)),
            Item("other.jpg", 10, HashOf(2), Direction(2)),                 // same time, different motif
            Item("later.jpg", 3 * 3600, HashOf(1)),                         // same motif, hours later
        };

        var groups = SimilarPictures.FindGroups(items, SimilarityOptions.Normal(TimeSpan.FromMinutes(5)));

        var group = Assert.Single(groups);
        Assert.Equal(["burst1.jpg", "burst2.jpg", "burst3.jpg", "anchor.jpg", "reframed.jpg"],
            group.Pictures.Select(p => p.RelativePath));
    }

    [Fact]
    public void A_wider_time_window_joins_pictures_taken_further_apart()
    {
        var items = new[] { Item("a.jpg", 0, HashOf(1)), Item("b.jpg", 20 * 60, HashOf(1)) };

        Assert.Empty(SimilarPictures.FindGroups(items, SimilarityOptions.Normal(TimeSpan.FromMinutes(15))));
        Assert.Single(SimilarPictures.FindGroups(items, SimilarityOptions.Normal(TimeSpan.FromHours(1))));
    }

    [Fact]
    public void Strictness_decides_whether_the_same_scene_framed_differently_counts()
    {
        var a = Item("a.jpg", 0, HashOf(1), Direction(1));
        var b = Item("b.jpg", 30, HashOf(2), Direction(1, 0.45f)); // cosine about 0.91

        Assert.Empty(SimilarPictures.FindGroups([a, b], SimilarityOptions.Strict(TimeSpan.FromMinutes(5))));
        Assert.Single(SimilarPictures.FindGroups([a, b], SimilarityOptions.Loose(TimeSpan.FromMinutes(5))));
    }

    [Fact]
    public void File_dates_copies_and_far_apart_places_do_not_make_a_series()
    {
        var items = new[]
        {
            Item("a.jpg", 0, HashOf(1)),
            Item("copy of a.jpg", 0, HashOf(1), crc: "a.jpg"),                     // same content: counted once
            Item("filedate.jpg", 1, HashOf(1), source: DateSource.FileDate),      // time is the copy time
            Item("munich.jpg", 0, HashOf(3), lat: 48.137, lon: 11.575),
            Item("berlin.jpg", 5, HashOf(3), lat: 52.520, lon: 13.405),           // same look, other city
        };

        Assert.Empty(SimilarPictures.FindGroups(items, SimilarityOptions.Normal(TimeSpan.FromMinutes(5))));
    }

    [Fact]
    public void The_best_picture_is_sharp_first_then_rated_highest()
    {
        var blurryButPretty = Item("blurry.jpg", 0, HashOf(1), aesthetic: 9, sharpness: 10);
        var sharp = Item("sharp.jpg", 1, HashOf(1), aesthetic: 6);
        var sharper = Item("better.jpg", 2, HashOf(1), aesthetic: 7);

        var group = Assert.Single(SimilarPictures.FindGroups([blurryButPretty, sharp, sharper], SimilarityOptions.Normal(TimeSpan.FromMinutes(1))));
        Assert.Equal("better.jpg", group.Best.RelativePath);
    }

    // ---- more like this -------------------------------------------------------------------------

    [Fact]
    public void More_like_ranks_by_content_and_optionally_prefers_pictures_from_the_same_time()
    {
        var target = Item("target.jpg", 0, HashOf(1), Direction(1));
        var sameDayClose = Item("same-day.jpg", 3600, HashOf(5), Direction(1, 0.5f));          // cosine ~0.89
        var yearsAgoCloser = Item("years-ago.jpg", -3 * 365 * 86400.0, HashOf(6), Direction(1, 0.4f)); // ~0.93
        var unrelated = Item("unrelated.jpg", 60, HashOf(2), Direction(2));
        var copy = Item("copy.jpg", 0, HashOf(1), Direction(1), crc: "target.jpg");
        var all = new[] { target, sameDayClose, yearsAgoCloser, unrelated, copy };

        var byContent = SimilarPictures.MoreLike(target, all);
        Assert.Equal(["years-ago.jpg", "same-day.jpg", "unrelated.jpg"], byContent.Select(h => h.Picture.RelativePath));

        var byTimeToo = SimilarPictures.MoreLike(target, all, timeWeight: 0.05f);
        Assert.Equal("same-day.jpg", byTimeToo[0].Picture.RelativePath);
    }

    // ---- stored by the rating -------------------------------------------------------------------

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private PhotoIndex Index() => new(Path.Combine(_root, PhotoIndex.FileName));

    private AnalysisResult Analyze(PhotoIndex index, IQualityAnalyzer quality, bool similarity = false) =>
        ArchiveAnalyzer.Run(index, _root, new AnalysisOptions(true, Rating: true, Similarity: similarity), analyzer: quality,
            crcIndex: CrcIndex.LoadUnshared(_root), parallelism: 2);

    [Fact]
    public void The_rating_stores_hash_and_embedding_and_the_series_come_from_the_index()
    {
        Write(@"Photos\2024\20240714_150000.jpg", "score5 motif1");
        Write(@"Photos\2024\20240714_150004.jpg", "score8 motif1 x");
        Write(@"Photos\2024\20240714_150010.jpg", "score6 motif2");
        var index = Index();

        Analyze(index, new FakeSimilarQuality());
        var items = index.SimilarityItems();

        Assert.Equal(3, items.Count);
        Assert.All(items, i => Assert.NotNull(i.Embedding));
        Assert.All(items, i => Assert.Equal(DateSource.FileName, i.Source));
        var group = Assert.Single(SimilarPictures.FindGroups(items, SimilarityOptions.Normal(TimeSpan.FromMinutes(5))));
        Assert.Equal(2, group.Pictures.Count);
        Assert.EndsWith("20240714_150004.jpg", group.Best.RelativePath);
        Assert.Equal(new SimilarityStats(3, 3), index.SimilarityStatistics());
    }

    [Fact]
    public void Pictures_rated_before_similarity_existed_are_rated_again_only_when_asked()
    {
        Write(@"Photos\2024\20240714_150000.jpg", "score5 motif1");
        Write(@"Photos\2024\20240714_150004.jpg", "score8 motif1 x");
        var index = Index();
        Analyze(index, new FakeQuality()); // the old rating: no hash, no embedding
        Assert.Empty(index.SimilarityItems());
        Assert.Equal(new SimilarityStats(2, 0), index.SimilarityStatistics());

        var plain = new FakeSimilarQuality();
        Analyze(index, plain);
        Assert.Equal(0, plain.Calls); // an ordinary analysis (e.g. after a sync) does not rate everything again

        var backfill = new FakeSimilarQuality();
        Analyze(index, backfill, similarity: true);
        Assert.Equal(2, backfill.Calls);
        Assert.Equal(2, index.SimilarityItems().Count);

        var again = new FakeSimilarQuality();
        Analyze(index, again, similarity: true);
        Assert.Equal(0, again.Calls);
    }
}
