using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Content;
using ImageCommander.Logic.Recognition.Events;
using ImageCommander.Logic.Recognition.Quality;
using ImageCommander.Logic.Recognition.Similar;

namespace ImageCommander.Logic.Tests;

/// <summary>Content search, best-of selection, junk finder, events, saved searches and person profiles.</summary>
public sealed class ContentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ic-tests", Guid.NewGuid().ToString("N"));

    public ContentTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private PhotoIndex NewIndex() => new(Path.Combine(_root, PhotoIndex.FileName));

    /// <summary>Adds a rated picture whose embedding points at <paramref name="motif"/>.</summary>
    private static void AddPicture(PhotoIndex index, string path, DateTime taken, int motif, float aesthetic = 5,
        double? lat = null, double? lon = null, DateSource source = DateSource.Exif, float tilt = 0)
    {
        index.Upsert([new PhotoRecord(path, 100, DateTime.UtcNow, taken, source, lat, lon, null)]);
        var crc = "c" + path.GetHashCode().ToString("x8");
        index.SetCrcs([(path, crc)]);
        index.SaveQualityScans([new QualityScan(crc, 100,
            new QualityResult(aesthetic, PictureQuality.BlurThreshold * 10, SimilarityTests.Direction(motif, tilt), SimilarityTests.HashOf(motif + (int)(tilt * 1000))))],
            QualityModels.Version);
    }

    // ---- tokenizer and translation --------------------------------------------------------------

    [Fact]
    public void Tokenizer_merges_by_rank_and_frames_the_text()
    {
        // tiny vocabulary: "dog" is one token after merges d+o, do+g</w>
        var vocab = new Dictionary<string, int> { ["do"] = 1, ["dog</w>"] = 2, ["a</w>"] = 3, [".</w>"] = 4, ["g</w>"] = 5 };
        var merges = ClipTokenizer.ReadMerges(["#version: 0.2", "d o", "do g</w>"]);
        var tokenizer = new ClipTokenizer(vocab, merges);

        Assert.Equal([ClipTokenizer.StartOfText, 3, 2, 4, ClipTokenizer.EndOfText], tokenizer.Encode("A  DOG."));
    }

    [Fact]
    public void Tokenizer_cuts_long_texts_but_keeps_the_end_token()
    {
        var tokenizer = new ClipTokenizer(new Dictionary<string, int> { ["a</w>"] = 3 }, []);
        var ids = tokenizer.Encode(string.Join(' ', Enumerable.Repeat("a", 200)));
        Assert.Equal(ClipTokenizer.ContextLength, ids.Length);
        Assert.Equal(ClipTokenizer.EndOfText, ids[^1]);
    }

    [Theory]
    [InlineData("Hund am Strand", "dog at the beach")]
    [InlineData("Hunde im Schnee", "dogs in the snow")]
    [InlineData("Bäume", "trees")]
    [InlineData("Katzen", "cats")]
    [InlineData("golden retriever", "golden retriever")]
    [InlineData("Geburtstagstorte mit Kerzen", "birthday cake with candles")]
    public void German_search_words_are_translated(string german, string english) =>
        Assert.Equal(english, SearchTranslation.ToEnglish(german));

    // ---- content filter in the index --------------------------------------------------------------

    [Fact]
    public void Content_filter_finds_matching_pictures_best_first()
    {
        var index = NewIndex();
        var t = new DateTime(2024, 5, 1, 12, 0, 0);
        AddPicture(index, "Photos/2024/dog1.jpg", t, motif: 3);
        AddPicture(index, "Photos/2024/dog2.jpg", t.AddDays(1), motif: 3, tilt: 0.5f);
        AddPicture(index, "Photos/2024/beach.jpg", t.AddDays(2), motif: 7);

        var query = SimilarityTests.Direction(3);
        Assert.Equal(1f, index.ContentTopScore(query)!.Value, 2);

        var (hits, total) = index.Search(new PhotoQuery(Content: new ContentFilter(query, 0.5f)));
        Assert.Equal(2, total);
        Assert.Equal(["Photos/2024/dog1.jpg", "Photos/2024/dog2.jpg"], hits.Select(h => h.RelativePath));
        Assert.True(hits[0].Match > hits[1].Match);

        // the facets count only what matches
        var facets = index.Facets(new PhotoQuery(Content: new ContentFilter(query, 0.5f)));
        Assert.Equal(2, facets.Years.Single().Count);
    }

    [Fact]
    public void Embeddings_of_pictures_can_be_averaged_for_more_like_these()
    {
        var index = NewIndex();
        var t = new DateTime(2024, 5, 1, 12, 0, 0);
        AddPicture(index, "Photos/2024/a.jpg", t, motif: 3);
        AddPicture(index, "Photos/2024/b.jpg", t, motif: 4);
        Assert.Equal(2, index.EmbeddingsOf(["Photos/2024/a.jpg", "Photos/2024/b.jpg", "missing.jpg"]).Count);
    }

    [Fact]
    public void Area_on_this_day_and_two_people_filter()
    {
        var index = NewIndex();
        var today = DateTime.Today;
        AddPicture(index, "Photos/a.jpg", new DateTime(today.Year - 3, today.Month, today.Day, 10, 0, 0), 1, lat: 50, lon: 8);
        AddPicture(index, "Photos/b.jpg", new DateTime(today.Year - 1, today.Month, today.Day, 10, 0, 0), 2, lat: 40, lon: 3);
        AddPicture(index, "Photos/c.jpg", today.AddDays(-40).AddHours(10), 3, lat: 50.1, lon: 8.1);
        AddPicture(index, "Photos/d.jpg", new DateTime(today.Year - 2, today.Month, today.Day), 4, source: DateSource.FileDate);

        Assert.Equal(2, index.Search(new PhotoQuery(OnThisDay: today)).Total); // the file date does not count
        Assert.Equal((2, 2), index.OnThisDayCount(today));

        var area = new GeoArea(49.5, 7.5, 50.5, 8.5);
        Assert.Equal(["Photos/c.jpg", "Photos/a.jpg"], index.Search(new PhotoQuery(Area: area)).Hits.Select(h => h.RelativePath));
        Assert.True(new GeoArea(-10, 170, 10, -170).Contains(0, 179)); // across the date line
        Assert.False(new GeoArea(-10, 170, 10, -170).Contains(0, 0));
    }

    // ---- saved searches and profiles --------------------------------------------------------------

    [Fact]
    public void Saved_searches_are_stored_replaced_and_deleted()
    {
        var index = NewIndex();
        var id = index.SaveSearch("Urlaub", "{\"a\":1}");
        index.SaveSearch("urlaub", "{\"a\":2}"); // same name (case-insensitive) replaces
        var saved = Assert.Single(index.SavedSearches());
        Assert.Equal(id, saved.Id);
        Assert.Equal("{\"a\":2}", saved.State);
        index.DeleteSavedSearch(id);
        Assert.Empty(index.SavedSearches());
    }

    [Fact]
    public void Age_on_a_day()
    {
        var birthday = new DateOnly(2015, 6, 20);
        Assert.Equal(8, PhotoIndex.AgeOn(birthday, new DateTime(2024, 6, 19)));
        Assert.Equal(9, PhotoIndex.AgeOn(birthday, new DateTime(2024, 6, 20)));
        Assert.Null(PhotoIndex.AgeOn(birthday, new DateTime(2014, 1, 1)));
    }

    // ---- best of ----------------------------------------------------------------------------------

    private static SimilarityItem Item(string name, DateTime taken, int motif, float aesthetic, float sharpness = 1000, float tilt = 0) =>
        new(name, name, 100, taken, DateSource.Exif, null, null, null, SimilarityTests.HashOf(motif), SimilarityTests.Direction(motif, tilt), aesthetic, sharpness);

    [Fact]
    public void Best_selection_skips_lookalikes_blurry_pictures_and_spreads_over_days()
    {
        var day1 = new DateTime(2024, 1, 1, 12, 0, 0);
        var day2 = day1.AddDays(1);
        var items = new[]
        {
            Item("best", day1, 1, 9),
            Item("burst-of-best", day1.AddSeconds(2), 1, 8.9f, tilt: 0.1f), // same motif
            Item("blurry", day1, 2, 9.5f, sharpness: 10),
            Item("good-day1", day1, 3, 7),
            Item("day2", day2, 4, 6.8f),
        };
        var picked = BestSelection.Pick(items, 3);
        Assert.Equal(["best", "good-day1", "day2"], picked.Select(p => p.RelativePath).OrderBy(x => x == "day2").ThenBy(x => x != "best"));
        Assert.DoesNotContain(picked, p => p.RelativePath is "burst-of-best" or "blurry");
    }

    // ---- junk -------------------------------------------------------------------------------------

    [Fact]
    public void Junk_is_found_where_a_junk_description_wins()
    {
        // descriptions: motif 10 = screenshot, motif 11 = ordinary photo
        var prompts = new JunkFinder.Prompts([(JunkFinder.Screenshots, SimilarityTests.Direction(10)), (null, SimilarityTests.Direction(11))]);
        var t = new DateTime(2024, 1, 1);
        var items = new[]
        {
            Item("shot.jpg", t, 10, 5),
            Item("photo.jpg", t, 11, 5),
            Item("blurry.jpg", t, 11, 5, sharpness: 5),
        };
        var hits = JunkFinder.Find(items, prompts);
        Assert.Equal(2, hits.Count);
        Assert.Equal(JunkFinder.Screenshots, hits.Single(h => h.Picture.RelativePath == "shot.jpg").Kind);
        Assert.Equal(JunkFinder.Blurry, hits.Single(h => h.Picture.RelativePath == "blurry.jpg").Kind);
    }

    // ---- events -----------------------------------------------------------------------------------

    [Fact]
    public void Events_are_trips_away_from_home_and_busy_hours()
    {
        var items = new List<TimelineItem>();
        var t = new DateTime(2024, 3, 1, 10, 0, 0);
        // home: Frankfurt, many pictures spread over months
        for (int i = 0; i < 60; i++) items.Add(new TimelineItem($"home{i}.jpg", t.AddDays(i * 2), 50.11, 8.68, "Frankfurt", "Deutschland", 5));
        // a trip to Mallorca over four days, with pictures without GPS in between
        var trip = new DateTime(2024, 8, 10, 9, 0, 0);
        for (int i = 0; i < 12; i++)
            items.Add(new TimelineItem($"trip{i}.jpg", trip.AddHours(i * 8), i % 3 == 0 ? null : 39.57, i % 3 == 0 ? null : 2.65,
                i % 3 == 0 ? null : "Palma", i % 3 == 0 ? null : "España", 6));
        // a party at home: 20 pictures within two hours
        var party = new DateTime(2024, 9, 14, 15, 0, 0);
        for (int i = 0; i < 20; i++) items.Add(new TimelineItem($"party{i}.jpg", party.AddMinutes(i * 6), null, null, null, null, 5));

        var events = EventFinder.Find(items);
        Assert.Equal(2, events.Count);
        var occasion = events[0];
        Assert.Equal(EventKind.Occasion, occasion.Kind);
        Assert.Equal(20, occasion.Pictures.Count);
        var found = events[1];
        Assert.Equal(EventKind.Trip, found.Kind);
        Assert.Equal(12, found.Pictures.Count);
        Assert.Equal("Reise: Palma · España", found.Title); // the home country is left out
        Assert.Equal(6, found.Covers(6).Count);
    }

    // ---- saved events and the map route -------------------------------------------------------------

    private static PhotoEvent Trip(DateTime start, params (double Lat, double Lon, string City, int Hours)[] places)
    {
        var pictures = places.Select((p, i) => new TimelineItem($"p{i}.jpg", start.AddHours(p.Hours), p.Lat, p.Lon, p.City, "España", i)).ToList();
        return new PhotoEvent(EventKind.Trip, pictures[0].Taken, pictures[^1].Taken, "Reise: x", pictures, "Palma, Alcúdia (España)");
    }

    [Fact]
    public void Suggested_event_names_have_date_and_place()
    {
        var trip = Trip(new DateTime(2024, 8, 10, 9, 0, 0), (39.57, 2.65, "Palma", 0), (39.85, 3.12, "Alcúdia", 100));
        Assert.Equal("2024-08-10 bis 14.08. Palma, Alcúdia (España)", EventFinder.SuggestName(trip));
        var party = new PhotoEvent(EventKind.Occasion, new DateTime(2024, 9, 14, 15, 0, 0), new DateTime(2024, 9, 14, 17, 0, 0), "Samstag", [], null);
        Assert.Equal("2024-09-14 Samstag", EventFinder.SuggestName(party));
    }

    [Fact]
    public void Saved_events_are_found_again_when_they_grew()
    {
        var index = NewIndex();
        var trip = Trip(new DateTime(2024, 8, 10, 9, 0, 0), (39.57, 2.65, "Palma", 0), (39.85, 3.12, "Alcúdia", 100));
        var album = index.CreateAlbum("Mallorca");
        index.SaveEvent(trip, album);
        var grown = trip with { End = trip.End.AddDays(1) };
        var saved = index.SavedEvents();
        Assert.Equal("Mallorca", PhotoIndex.Match(grown, saved)!.AlbumName);
        Assert.Null(PhotoIndex.Match(grown with { Start = trip.Start.AddYears(1), End = trip.End.AddYears(1) }, saved));
        index.DeleteAlbum(album);
        Assert.Empty(index.SavedEvents()); // the album is gone: the event is no longer saved
    }

    [Fact]
    public void Route_goes_from_home_through_the_places_and_back()
    {
        var first = Trip(new DateTime(2024, 8, 10, 9, 0, 0),
            (39.570, 2.650, "Palma", 0), (39.571, 2.651, "Palma", 2), // same place
            (39.850, 3.120, "Alcúdia", 30), (39.570, 2.650, "Palma", 60));
        var second = Trip(new DateTime(2024, 10, 1, 9, 0, 0), (52.52, 13.40, "Berlin", 0), (52.53, 13.41, "Berlin", 5));
        var home = (50.11, 8.68);
        var stops = TripRoute.Build([second, first], home);
        Assert.Equal(["Zu Hause", "Palma", "Alcúdia", "Palma", "Zu Hause", "Berlin", "Zu Hause"], stops.Select(s => s.Place));
        Assert.Equal(2, stops[1].Pictures);
        Assert.Equal(new DateTime(2024, 10, 1, 9, 0, 0), stops[4].Leave); // home between the trips is one stop
    }
}
