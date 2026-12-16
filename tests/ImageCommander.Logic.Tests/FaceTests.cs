using System.IO.Hashing;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Faces;

namespace ImageCommander.Logic.Tests;

/// <summary>Stands in for the ONNX models: every picture whose content starts with a person tag gets one face
/// with that person's fingerprint (plus a little noise), so the indexer, grouping and naming can be tested.</summary>
internal sealed class FakeAnalyzer : IFaceAnalyzer
{
    public int Calls;

    public List<FaceResult> Analyze(byte[] fileContent)
    {
        Interlocked.Increment(ref Calls);
        var text = System.Text.Encoding.ASCII.GetString(fileContent);
        if (text.StartsWith("broken")) throw new NotSupportedException("no codec");
        var faces = new List<FaceResult>();
        foreach (var tag in text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t.StartsWith("person")))
        {
            int person = int.Parse(tag["person".Length..]);
            faces.Add(new FaceResult(0.1f, 0.1f, 0.2f, 0.2f, 0.95f,
                FaceTests.Fingerprint(person, seed: (int)Crc32.HashToUInt32(fileContent) + faces.Count), [1, 2, 3]));
        }
        return faces;
    }
}

public sealed class FaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ic-tests", Guid.NewGuid().ToString("N"));

    public FaceTests() => Directory.CreateDirectory(_root);

    /// <summary>A person's fingerprint: a fixed direction per person, plus a little noise.</summary>
    internal static float[] Fingerprint(int person, int seed, float noise = 0.25f)
    {
        var basis = new Random(person * 7919);
        var jitter = new Random(seed);
        var v = new float[FaceEmbedder.Dimensions];
        for (int i = 0; i < v.Length; i++) v[i] = (float)(basis.NextDouble() * 2 - 1) + noise * (float)(jitter.NextDouble() * 2 - 1);
        FaceEmbedder.Normalize(v);
        return v;
    }

    private void Write(string relative, string content, DateTime? time = null)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTime(path, time ?? new DateTime(2024, 5, 1, 12, 0, 0));
    }

    private PhotoIndex Index() => new(Path.Combine(_root, PhotoIndex.FileName));

    // ---- geometry ---------------------------------------------------------------------------

    [Fact]
    public void Similarity_estimate_recovers_rotation_scale_and_shift()
    {
        var truth = new Similarity(1.5 * Math.Cos(0.3), 1.5 * Math.Sin(0.3), 12, -7);
        var from = new PointF[] { new(10, 20), new(40, 22), new(25, 40), new(15, 55), new(38, 54) };
        var to = from.Select(truth.Apply).ToArray();

        var estimate = Similarity.Estimate(from, to);

        Assert.Equal(truth.A, estimate.A, 4);
        Assert.Equal(truth.B, estimate.B, 4);
        Assert.Equal(truth.Tx, estimate.Tx, 3);
        Assert.Equal(truth.Ty, estimate.Ty, 3);
        var back = estimate.Invert(to[2]);
        Assert.Equal(from[2].X, back.X, 3);
        Assert.Equal(from[2].Y, back.Y, 3);
    }

    [Theory]
    [InlineData(1, 2, 1, new byte[] { 1, 2 })]
    [InlineData(3, 2, 1, new byte[] { 2, 1 })]
    [InlineData(6, 1, 2, new byte[] { 1, 2 })] // rotated clockwise: left pixel on top
    [InlineData(8, 1, 2, new byte[] { 2, 1 })] // counter-clockwise: right pixel on top
    public void Orientation_turns_the_picture_upright(int orientation, int width, int height, byte[] expectedBlue)
    {
        var image = new BgrImage(2, 1, [1, 0, 0, 2, 0, 0]); // two pixels, blue 1 and 2

        var upright = image.Oriented(orientation);

        Assert.Equal((width, height), (upright.Width, upright.Height));
        Assert.Equal(expectedBlue, new[] { upright.Pixels[0], upright.Pixels[3] });
    }

    [Fact]
    public void Shrinking_averages_the_pixels()
    {
        var image = new BgrImage(2, 2, [0, 0, 0, 100, 100, 100, 100, 100, 100, 200, 200, 200]);
        Assert.Equal(new byte[] { 100, 100, 100 }, image.Resized(1, 1).Pixels);
    }

    [Fact]
    public void Overlapping_detections_keep_the_best()
    {
        var marks = new PointF[5];
        var faces = new List<DetectedFace>
        {
            new(0, 0, 100, 100, 0.92f, marks),
            new(5, 5, 100, 100, 0.95f, marks),
            new(300, 300, 50, 50, 0.91f, marks),
        };

        var kept = FaceDetector.NonMaximumSuppression(faces, 0.3f);

        Assert.Equal([0.95f, 0.91f], kept.Select(f => f.Score));
    }

    // ---- grouping ---------------------------------------------------------------------------

    [Fact]
    public void Grouping_separates_people_and_leaves_strangers_alone()
    {
        var vectors = new List<float[]>();
        for (int i = 0; i < 12; i++) vectors.Add(Fingerprint(1, seed: i));
        for (int i = 0; i < 5; i++) vectors.Add(Fingerprint(2, seed: 100 + i));
        vectors.Add(Fingerprint(3, seed: 999));

        var labels = FaceClusterer.Cluster(vectors, FaceClusterer.GroupThreshold);

        Assert.Single(labels.Take(12).Distinct());
        Assert.Single(labels.Skip(12).Take(5).Distinct());
        Assert.Equal(3, labels.Distinct().Count());
        Assert.Equal(1, labels[0]); // largest group first
        Assert.Equal(2, labels[12]);
    }

    [Fact]
    public void Suggestions_need_a_close_match_and_respect_rejections()
    {
        var confirmed = new List<FaceVector>
        {
            new(1, 10, true, Fingerprint(1, seed: 1)),
            new(2, 20, true, Fingerprint(2, seed: 2)),
        };
        var open = new List<FaceVector>
        {
            new(3, null, false, Fingerprint(1, seed: 3)),
            new(4, null, false, Fingerprint(2, seed: 4)),
            new(5, null, false, Fingerprint(7, seed: 5)), // nobody known
        };

        Assert.Equal([(3L, 10L), (4L, 20L)], FaceClusterer.Suggest(open, confirmed, new HashSet<(long, long)>()));
        Assert.Equal([(4L, 20L)], FaceClusterer.Suggest(open, confirmed, new HashSet<(long, long)> { (3, 10) }));
    }

    // ---- indexer and naming -----------------------------------------------------------------

    [Fact]
    public void Each_picture_content_is_scanned_once_even_when_copied_or_renamed()
    {
        Write(@"Photos\2024\a.jpg", "person1 beach");
        Write(@"Photos\2024\b.jpg", "person1 person2 party");
        Write(@"Photos\2024\copy of a.jpg", "person1 beach");
        Write(@"Photos\2024\c.heic", "broken");
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        var analyzer = new FakeAnalyzer();
        var crcs = CrcIndex.LoadUnshared(_root);

        var first = FaceIndexer.Run(index, _root, analyzer, crcs, parallelism: 2);

        Assert.True(first.Completed);
        Assert.Equal((4, 2, 1, 3, 1), (first.Pictures, first.Scanned, first.AlreadyScanned, first.Faces, first.Unreadable));
        Assert.Equal(3, analyzer.Calls); // the copy was recognised by its CRC
        Assert.True(crcs.TryGet(@"Photos\2024\a.jpg", 13, File.GetLastWriteTimeUtc(Path.Combine(_root, @"Photos\2024\a.jpg")), out _));

        // renamed and moved: same content, nothing to scan; the unreadable picture is not tried again
        Directory.CreateDirectory(Path.Combine(_root, "Photos", "2025"));
        File.Move(Path.Combine(_root, @"Photos\2024\b.jpg"), Path.Combine(_root, @"Photos\2025\party.jpg"));
        PhotoIndexer.Run(index, _root, false, null);
        var second = FaceIndexer.Run(index, _root, analyzer, null);

        Assert.Equal((0, 4), (second.Scanned, second.AlreadyScanned));
        Assert.Equal(3, analyzer.Calls);
        Assert.Equal(2, index.FaceStatistics().ScannedPictures);
    }

    [Fact]
    public void Changed_picture_is_scanned_again()
    {
        Write(@"Photos\2024\a.jpg", "person1");
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        var analyzer = new FakeAnalyzer();
        FaceIndexer.Run(index, _root, analyzer, null);

        Write(@"Photos\2024\a.jpg", "person1 person2", new DateTime(2024, 6, 1));
        PhotoIndexer.Run(index, _root, false, null);
        var second = FaceIndexer.Run(index, _root, analyzer, null);

        Assert.Equal((1, 2), (second.Scanned, second.Faces));
    }

    [Fact]
    public void Named_group_becomes_searchable_and_new_faces_are_suggested()
    {
        for (int i = 0; i < 6; i++) Write($@"Photos\2024\p1_{i}.jpg", $"person1 shot{i}");
        for (int i = 0; i < 3; i++) Write($@"Photos\2024\p2_{i}.jpg", $"person2 shot{i}");
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        FaceIndexer.Run(index, _root, new FakeAnalyzer(), null);
        FaceClusterer.Refresh(index);

        var groups = index.FaceGroups();
        Assert.Equal([6, 3], groups.Select(g => g.Faces));

        long julia = index.NameGroup(groups[0].Cluster, "Julia");
        Assert.Equal(6, index.Search(new PhotoQuery(PersonId: julia)).Total);
        Assert.Equal(("Julia", 6, 6, 0), index.Persons().Select(p => (p.Name, p.Photos, p.Faces, p.Unconfirmed)).Single());
        Assert.Single(index.FaceGroups()); // the named group is gone from the unnamed ones

        // a new picture of Julia arrives: suggested, not confirmed
        Write(@"Photos\2025\new.jpg", "person1 later");
        PhotoIndexer.Run(index, _root, false, null);
        FaceIndexer.Run(index, _root, new FakeAnalyzer(), null);
        var refresh = FaceClusterer.Refresh(index);
        Assert.Equal(1, refresh.Suggested);
        var person = index.Persons().Single();
        Assert.Equal((7, 1), (person.Photos, person.Unconfirmed));
        Assert.False(index.FacesOfPerson(julia)[0].Confirmed); // suggestions are listed first

        // "not Julia": removed and never suggested for her again
        var wrong = index.FacesOfPerson(julia)[0].Id;
        index.RemoveFromPerson([wrong]);
        Assert.Equal(0, FaceClusterer.Refresh(index).Suggested);
        Assert.Equal(6, index.Persons().Single().Faces);

        // the place/time search combines with the person
        Assert.Equal(0, index.Search(new PhotoQuery(PersonId: julia, From: new DateTime(2025, 1, 1))).Total);
    }

    [Fact]
    public void Filter_lists_only_offer_what_matches_the_other_chosen_filters()
    {
        for (int i = 0; i < 3; i++) Write($@"Photos\2024\julia_{i}.jpg", $"person1 shot{i}");
        Write(@"Photos\2023\julia_old.jpg", "person1 old", new DateTime(2023, 7, 1));
        for (int i = 0; i < 3; i++) Write($@"Photos\2023\tom_{i}.jpg", $"person2 shot{i}", new DateTime(2023, 8, 1));
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        FaceIndexer.Run(index, _root, new FakeAnalyzer(), null);
        FaceClusterer.Refresh(index);
        var groups = index.FaceGroups();
        long julia = index.NameGroup(groups[0].Cluster, "Julia");
        long tom = index.NameGroup(groups[1].Cluster, "Tom");
        index.SetPlaces([
            (@"Photos\2024\julia_0.jpg", new GeoPlace("Berlin", "Berlin", null, null, "DE", "Deutschland", "Germany", 1)),
            (@"Photos\2023\tom_0.jpg", new GeoPlace("Rom", "Rom", null, null, "IT", "Italien", "Italy", 1)),
        ]);
        long album = index.CreateAlbum("Urlaub");
        index.AddToAlbum(album, [@"Photos\2024\julia_0.jpg", @"Photos\2023\tom_0.jpg"]);

        // year 2024 first: only Julia, only Berlin; the year list itself and the album list ignore the year
        var y2024 = index.Facets(new PhotoQuery(From: new DateTime(2024, 1, 1), To: new DateTime(2024, 12, 31)));
        Assert.Equal([(2024, 3), (2023, 4)], y2024.Years.Select(y => (y.Year, y.Count)));
        Assert.Equal([(julia, 3)], y2024.Persons.Select(p => (p.Key, p.Value)));
        Assert.Equal("Berlin", Assert.Single(y2024.Places).Place);
        Assert.Equal(2, y2024.Albums[album]);

        // Tom first: only 2023, only Rom; the person list itself still offers everyone
        var withTom = index.Facets(new PhotoQuery(PersonId: tom));
        Assert.Equal([(2023, 3)], withTom.Years.Select(y => (y.Year, y.Count)));
        Assert.Equal("Rom", Assert.Single(withTom.Places).Place);
        Assert.Equal((4, 3), (withTom.Persons[julia], withTom.Persons[tom]));
        Assert.Equal(1, withTom.Albums[album]);

        // a place chosen exactly, then a person
        var berlin = new PhotoQuery(Place: "Berlin", Country: "Deutschland");
        Assert.Equal(1, index.Search(berlin).Total);
        Assert.Equal([(julia, 1)], index.Facets(berlin).Persons.Select(p => (p.Key, p.Value)));
        Assert.Equal(0, index.Search(berlin with { PersonId = tom }).Total);

        // "Mit Personen": every picture with a face, combined with the year
        Write(@"Photos\2024\landscape.jpg", "no face here");
        PhotoIndexer.Run(index, _root, false, null);
        FaceIndexer.Run(index, _root, new FakeAnalyzer(), null);
        Assert.Equal(7, index.Search(new PhotoQuery(WithPeople: true)).Total);
        Assert.Equal(8, index.Search(new PhotoQuery()).Total);
        Assert.Equal(3, index.Facets(new PhotoQuery(From: new DateTime(2024, 1, 1))).WithPeople);
        Assert.Equal([(2024, 3), (2023, 4)], index.Facets(new PhotoQuery(WithPeople: true)).Years.Select(y => (y.Year, y.Count)));
    }

    [Fact]
    public void Giving_two_people_the_same_name_merges_them()
    {
        Write(@"Photos\2024\a.jpg", "person1");
        Write(@"Photos\2024\b.jpg", "person2");
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        FaceIndexer.Run(index, _root, new FakeAnalyzer(), null);
        var faces = index.FaceVectors();
        long first = index.NameFaces([faces[0].Id], "Oma");
        long second = index.NameFaces([faces[1].Id], "Omi");

        long merged = index.RenamePerson(second, "oma");

        Assert.Equal(first, merged);
        var person = Assert.Single(index.Persons());
        Assert.Equal(("Oma", 2), (person.Name, person.Photos));
    }

    [Fact]
    public void Ignored_group_and_deleted_person_leave_the_lists()
    {
        for (int i = 0; i < 3; i++) Write($@"Photos\2024\s{i}.jpg", $"person5 shot{i}");
        Write(@"Photos\2024\me.jpg", "person1");
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        FaceIndexer.Run(index, _root, new FakeAnalyzer(), null);
        FaceClusterer.Refresh(index);

        index.IgnoreGroup(index.FaceGroups().Single().Cluster);
        long me = index.NameFaces([index.FaceVectors().Single().Id], "Ich");
        index.DeletePerson(me);
        FaceClusterer.Refresh(index);

        Assert.Empty(index.FaceGroups());
        Assert.Empty(index.Persons());
        Assert.Equal((1, 3), (index.FaceStatistics().Faces, index.FaceStatistics().Ignored));
    }

    [Fact]
    public void Faces_taken_out_of_a_named_group_go_to_unknown()
    {
        for (int i = 0; i < 3; i++) Write($@"Photos\2024\p1_{i}.jpg", $"person1 shot{i}");
        Write(@"Photos\2024\alone.jpg", "person2 alone");
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        FaceIndexer.Run(index, _root, new FakeAnalyzer(), null);
        FaceClusterer.Refresh(index);
        var group = index.FaceGroups().Single();
        var faces = index.FacesOfGroup(group.Cluster);
        Assert.Equal(3, faces.Count);
        Assert.Single(index.UnknownFaces()); // the single face of person 2 is in no group

        // the user deselects one face before naming the group
        var wrong = faces[2].Id;
        long julia = index.NameFaces([faces[0].Id, faces[1].Id], "Julia", notThem: [wrong]);

        Assert.Empty(index.FaceGroups());
        Assert.Equal(2, index.UnknownFaceCount());
        Assert.Contains(index.UnknownFaces(), f => f.Id == wrong);
        Assert.Equal(2, index.Persons().Single().Faces);
        Assert.Equal(0, FaceClusterer.SuggestPersons(index)); // not suggested for Julia again
        Assert.Contains((wrong, julia), index.Rejections());

        // pages of the unknown faces
        Assert.Equal(2, index.UnknownFaces(limit: 1).Concat(index.UnknownFaces(limit: 1, offset: 1)).Select(f => f.Id).Distinct().Count());
        Assert.Empty(index.UnknownFaces(limit: 1, offset: 2));
        Assert.True(index.UnknownFaces()[0].W > 0); // the face box comes along for the picture view

        // dragged onto Julia's name later
        Assert.True(index.AssignFaces([wrong], julia));
        Assert.Equal(1, index.UnknownFaceCount());
        Assert.Equal(3, index.Persons().Single().Faces);
        Assert.NotNull(index.Persons().Single().Thumbnail); // shown in the person list
        Assert.False(index.AssignFaces([wrong], 999));
    }

    [Fact]
    public void Hidden_person_hides_every_picture_showing_them()
    {
        Write(@"Photos\2023\alone.jpg", "person1 alone");
        Write(@"Photos\2024\together.jpg", "person1 person2 party");
        Write(@"Photos\2024\other.jpg", "person2 beach");
        Write(@"Photos\2024\stranger.jpg", "person3 street");
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        FaceIndexer.Run(index, _root, new FakeAnalyzer(), null);
        var faces = index.FaceVectors();
        Assert.Equal(5, faces.Count);
        // face ids follow the file order of the scan, so name by fingerprint instead
        long ex = index.NameFaces(faces.Where(f => FaceEmbedder.Similarity(f.Embedding, Fingerprint(1, 0)) > 0.8f).Select(f => f.Id).ToList(), "Ex");
        long tom = index.NameFaces(faces.Where(f => FaceEmbedder.Similarity(f.Embedding, Fingerprint(2, 0)) > 0.8f).Select(f => f.Id).ToList(), "Tom");

        index.SetPersonHidden(ex, true);

        Assert.Equal(2, index.Search(new PhotoQuery()).Total);                  // other.jpg, stranger.jpg
        Assert.Equal(0, index.Search(new PhotoQuery(PersonId: ex)).Total);
        Assert.Equal(1, index.Search(new PhotoQuery(PersonId: tom)).Total);     // not the party picture
        Assert.Equal([2024], index.Years().Select(y => y.Year));
        Assert.Equal(2, index.Years().Single().Count);
        Assert.Equal(("Tom", 1), index.Persons().Select(p => (p.Name, p.Photos)).Single());
        Assert.Single(index.FacesOfPerson(tom));
        Assert.Equal([@"Photos\2023\alone.jpg", @"Photos\2024\together.jpg"], index.HiddenPaths().Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal([("Ex", true), ("Tom", false)], index.Persons(includeHidden: true).Select(p => (p.Name, p.Hidden)));

        // merging a shown person into a hidden one keeps them hidden
        long merged = index.RenamePerson(tom, "ex");
        Assert.Equal(ex, merged);
        Assert.Empty(index.Persons());
        Assert.Equal(1, index.Search(new PhotoQuery()).Total);

        // only confirmed faces hide: a mere suggestion leaves the picture visible
        long stranger = faces.Single(f => FaceEmbedder.Similarity(f.Embedding, Fingerprint(3, 0)) > 0.8f).Id;
        index.SuggestPersons([(stranger, ex)]);
        Assert.Equal(1, index.Search(new PhotoQuery()).Total);
        index.ConfirmFaces([stranger]);
        Assert.Equal(0, index.Search(new PhotoQuery()).Total);

        index.SetPersonHidden(ex, false);
        Assert.Equal(4, index.Search(new PhotoQuery()).Total);
        Assert.Empty(index.HiddenPaths());
    }

    /// <summary>Rewrites a picture the way Ausrichtung does (new content, same view, file time kept)
    /// and tells the index.</summary>
    private void Rewrite(PhotoIndex index, string relative, string newContent)
    {
        var path = Path.Combine(_root, relative);
        var old = File.ReadAllBytes(path);
        var time = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, newContent);
        File.SetLastWriteTimeUtc(path, time);
        var now = File.ReadAllBytes(path);
        index.ContentRewritten(relative, CrcIndex.Format(Crc32.HashToUInt32(old)), old.Length,
            CrcIndex.Format(Crc32.HashToUInt32(now)), now.Length, time);
    }

    [Fact]
    public void Turned_picture_keeps_its_named_faces_without_a_new_scan()
    {
        Write(@"Photos\2024\side.jpg", "person1 sideways");
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        var analyzer = new FakeAnalyzer();
        FaceIndexer.Run(index, _root, analyzer, null);
        long julia = index.NameFaces([index.FaceVectors().Single().Id], "Julia");

        Rewrite(index, @"Photos\2024\side.jpg", "person1 upright!!");
        var photos = PhotoIndexer.Run(index, _root, false, null);
        var faces = FaceIndexer.Run(index, _root, analyzer, null);

        Assert.Equal((0, 1), (photos.Read, photos.Unchanged));       // index entry already up to date
        Assert.Equal((0, 1), (faces.Scanned, faces.AlreadyScanned)); // not scanned again
        Assert.Equal(1, analyzer.Calls);
        Assert.Equal(1, index.Search(new PhotoQuery(PersonId: julia)).Total);
        Assert.Equal((1, 1), (index.FaceStatistics().Faces, index.FaceStatistics().WithPerson));
    }

    [Fact]
    public void Turned_picture_with_a_copy_keeps_the_faces_for_both()
    {
        Write(@"Photos\2024\side.jpg", "person1 sideways");
        Write(@"Photos\2024\side copy.jpg", "person1 sideways");
        var index = Index();
        PhotoIndexer.Run(index, _root, false, null);
        FaceIndexer.Run(index, _root, new FakeAnalyzer(), null);
        var face = index.FaceVectors().Single().Id;
        index.NameFaces([face], "Julia");
        long tom = index.NameFaces([face], "Tom");
        index.RemoveFromPerson([face]); // "not Tom" must survive the copy too
        long julia = index.NameFaces([face], "Julia");

        Rewrite(index, @"Photos\2024\side.jpg", "person1 upright!!");
        PhotoIndexer.Run(index, _root, false, null);
        var faces = FaceIndexer.Run(index, _root, new FakeAnalyzer(), null);

        Assert.Equal(0, faces.Scanned);
        Assert.Equal(2, index.Search(new PhotoQuery(PersonId: julia)).Total);
        Assert.Equal(2, index.FaceStatistics().Faces);
        Assert.Equal(2, index.Rejections().Count(r => r.PersonId == tom));
    }

    // ---- real models (only if downloaded on this PC) ----------------------------------------

    [Fact]
    public void Real_models_find_no_face_in_a_plain_picture()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ImageCommander", "models");
        if (!FaceModels.IsAvailable(dir)) return;
        using var analyzer = FaceAnalyzer.Load(dir);
        var gray = new BgrImage(800, 600);
        Array.Fill(gray.Pixels, (byte)128);

        Assert.Empty(analyzer.Analyze(gray.ToJpeg()));

        using var embedder = new FaceEmbedder(FaceModels.PathOf(dir, FaceModels.Recognizer));
        var v = embedder.Embed(new BgrImage(112, 112));
        Assert.Equal(1f, FaceEmbedder.Similarity(v, v), 3);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
