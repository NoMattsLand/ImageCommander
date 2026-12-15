using System.Text;
using ImageCommander.Logic.Import;
using ImageCommander.Logic.Recognition;

namespace ImageCommander.Logic.Tests;

/// <summary>Builds a tiny JPEG that only carries an EXIF block with capture time and GPS position.</summary>
internal static class ExifJpeg
{
    public static byte[] Create(DateTime? taken, double? lat = null, double? lon = null)
    {
        var tiff = new List<byte>();
        void U16(int v) { tiff.Add((byte)v); tiff.Add((byte)(v >> 8)); }
        void U32(long v) { for (int i = 0; i < 4; i++) tiff.Add((byte)(v >> (8 * i))); }
        void Entry(int tag, int type, int count, long valueOrOffset) { U16(tag); U16(type); U32(count); U32(valueOrOffset); }

        bool gps = lat != null && lon != null;
        // Layout: header(8) | IFD0(30) @8 | ExifIFD(18) @38 | date(20) @56 | GPS IFD(54) @76 | lat(24) @130 | lon(24) @154
        tiff.AddRange("II"u8.ToArray()); U16(42); U32(8);
        U16(gps ? 2 : 1);
        Entry(0x8769, 4, 1, 38);
        if (gps) Entry(0x8825, 4, 1, 76);
        U32(0);
        while (tiff.Count < 38) tiff.Add(0);

        U16(taken != null ? 1 : 0);
        if (taken != null) Entry(0x9003, 2, 20, 56);
        U32(0);
        while (tiff.Count < 56) tiff.Add(0);
        tiff.AddRange(Encoding.ASCII.GetBytes((taken ?? default).ToString("yyyy:MM:dd HH:mm:ss") + "\0"));

        if (gps)
        {
            U16(4);
            Entry(1, 2, 2, lat >= 0 ? 'N' : 'S');
            Entry(2, 5, 3, 130);
            Entry(3, 2, 2, lon >= 0 ? 'E' : 'W');
            Entry(4, 5, 3, 154);
            U32(0);
            foreach (var v in new[] { Math.Abs(lat!.Value), Math.Abs(lon!.Value) })
            {
                int deg = (int)v; int min = (int)((v - deg) * 60); double sec = ((v - deg) * 60 - min) * 60;
                U32(deg); U32(1); U32(min); U32(1); U32((long)Math.Round(sec * 10000)); U32(10000);
            }
        }

        var app1 = new List<byte>();
        app1.AddRange("Exif\0\0"u8.ToArray());
        app1.AddRange(tiff);
        var jpeg = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE1, (byte)((app1.Count + 2) >> 8), (byte)(app1.Count + 2) };
        jpeg.AddRange(app1);
        jpeg.AddRange(new byte[] { 0xFF, 0xD9 });
        return jpeg.ToArray();
    }
}

public sealed class RecognitionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ic-tests", Guid.NewGuid().ToString("N"));

    // Real GeoNames lines (shortened alternate names), same column layout as cities1000.txt.
    private static readonly string[] Cities =
    [
        "2867714\tMünchen\tMuenchen\tMunich\t48.13743\t11.57549\tP\tPPLA\tDE\t\t02\t091\t09162\t09162000\t1260391\t\t524\tEurope/Berlin\t2023-10-12",
        "6559171\tMaxvorstadt\tMaxvorstadt\t\t48.14760\t11.56300\tP\tPPLX\tDE\t\t02\t091\t09162\t09162000\t51402\t\t\tEurope/Berlin\t2020-01-01",
        "2925533\tFrankfurt am Main\tFrankfurt am Main\t\t50.11552\t8.68417\tP\tPPLA2\tDE\t\t05\t064\t06412\t06412000\t650000\t\t\tEurope/Berlin\t2020-01-01",
        "2950159\tBerlin\tBerlin\t\t52.52437\t13.41053\tP\tPPLC\tDE\t\t16\t00\t11000\t11000000\t3426354\t\t\tEurope/Berlin\t2020-01-01",
        "1655559\tLuang Prabang\tLuang Prabang\t\t19.88601\t102.13503\tP\tPPLA\tLA\t\t17\t\t\t\t47378\t\t\tAsia/Vientiane\t2020-01-01",
        "2803448\tZwiesel\tZwiesel\t\t49.01693\t13.23765\tP\tPPL\tDE\t\t02\t092\t09276\t09276148\t10000\t\t\tEurope/Berlin\t2020-01-01",
    ];

    private static readonly string[] Admin1 =
    [
        "DE.02\tBavaria\tBavaria\t2951839",
        "DE.05\tHesse\tHesse\t2905330",
        "DE.16\tLand Berlin\tLand Berlin\t2950157",
        "LA.17\tLuang Prabang\tLuang Prabang\t1655558",
    ];

    public RecognitionTests() => Directory.CreateDirectory(_root);

    private string Write(string relative, byte[] data, DateTime? fileTime = null)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        if (fileTime != null) File.SetLastWriteTime(path, fileTime.Value);
        return path;
    }

    [Theory]
    [InlineData("20250510_154506(0).jpg", "2025-05-10 15:45:06", true)]
    [InlineData("IMG-20240429-WA0000.jpg", "2024-04-29 00:00:00", false)]
    [InlineData("PXL_20221231_235959123.jpg", "2022-12-31 23:59:59", true)]
    [InlineData("Screenshot_2021-03-12-10-00-00.png", "2021-03-12 10:00:00", true)]
    public void Reads_date_and_time_from_file_names(string name, string expected, bool hasTime)
    {
        Assert.True(FileNameDate.TryParse(name, out var date, out var withTime, new DateTime(2026, 12, 13)));
        Assert.Equal(DateTime.Parse(expected), date);
        Assert.Equal(hasTime, withTime);
    }

    [Fact]
    public void Reads_exif_date_and_gps()
    {
        var path = Write(@"Photos\2025\20250101_000000.jpg", ExifJpeg.Create(new DateTime(2025, 7, 4, 13, 14, 15), 48.1374, 11.5755));

        var meta = PhotoMetadataReader.Read(path);

        Assert.Equal(DateSource.Exif, meta.Source);
        Assert.Equal(new DateTime(2025, 7, 4, 13, 14, 15), meta.Taken);
        Assert.Equal(48.1374, meta.Latitude!.Value, 3);
        Assert.Equal(11.5755, meta.Longitude!.Value, 3);
    }

    [Fact]
    public void Southern_and_western_coordinates_are_negative()
    {
        var path = Write("x.jpg", ExifJpeg.Create(new DateTime(2020, 1, 1), -33.8688, -70.6693));
        var meta = PhotoMetadataReader.Read(path);
        Assert.Equal(-33.8688, meta.Latitude!.Value, 3);
        Assert.Equal(-70.6693, meta.Longitude!.Value, 3);
    }

    [Fact]
    public void Whatsapp_picture_without_exif_uses_the_name_then_the_file_date()
    {
        var wa = Write("IMG-20240429-WA0000.jpg", ExifJpeg.Create(null), new DateTime(2025, 1, 1));
        var plain = Write("DSC0001.jpg", [0xFF, 0xD8, 0xFF, 0xD9], new DateTime(2019, 6, 1, 8, 0, 0));

        Assert.Equal((new DateTime(2024, 4, 29), DateSource.FileName), (PhotoMetadataReader.Read(wa).Taken, PhotoMetadataReader.Read(wa).Source));
        Assert.Equal((new DateTime(2019, 6, 1, 8, 0, 0), DateSource.FileDate), (PhotoMetadataReader.Read(plain).Taken, PhotoMetadataReader.Read(plain).Source));
    }

    [Fact]
    public void Corrupt_file_falls_back_instead_of_failing()
    {
        var path = Write("20230303_101010.jpg", Encoding.ASCII.GetBytes("not a picture"));
        var meta = PhotoMetadataReader.Read(path);
        Assert.Equal(DateSource.FileName, meta.Source);
        Assert.Null(meta.Latitude);
    }

    [Fact]
    public void Geocoder_names_place_city_region_and_country()
    {
        var geo = GeoNamesGeocoder.FromLines(Cities, Admin1);

        var marienplatz = geo.Lookup(48.1374, 11.5755)!;
        Assert.Equal("München", marienplatz.Place);
        Assert.Null(marienplatz.City); // the place already is the big city
        Assert.Equal("Bavaria", marienplatz.Region);
        Assert.Equal("DE", marienplatz.CountryCode);
        Assert.Equal("Germany", marienplatz.CountryEnglish);

        var district = geo.Lookup(48.1480, 11.5620)!;
        Assert.Equal("Maxvorstadt", district.Place);
        Assert.Equal("München", district.City);

        var laos = geo.Lookup(19.89, 102.14)!;
        Assert.Equal("Luang Prabang", laos.Place);
        Assert.Equal("LA", laos.CountryCode);

        // Bavarian Forest village: nearest place, no big city within 25 km.
        var forest = geo.Lookup(49.05, 13.25)!;
        Assert.Equal("Zwiesel", forest.Place);
        Assert.Null(forest.City);
    }

    [Fact]
    public void Geocoder_gives_nothing_in_the_middle_of_the_ocean()
    {
        var geo = GeoNamesGeocoder.FromLines(Cities, Admin1);
        Assert.Null(geo.Lookup(0, -30));
    }

    [Fact]
    public void Index_finds_photos_by_place_and_time()
    {
        Write(@"Photos\2023\20230601_120000.jpg", ExifJpeg.Create(new DateTime(2023, 6, 1, 12, 0, 0), 48.1374, 11.5755));
        Write(@"Photos\2024\20240310_090000.jpg", ExifJpeg.Create(new DateTime(2024, 3, 10, 9, 0, 0), 50.1109, 8.6821));
        Write(@"Photos\2024\IMG-20240429-WA0000.jpg", ExifJpeg.Create(null));
        Write(@"Photos\2007\2007-01-19_Laos (14).JPG", ExifJpeg.Create(new DateTime(2007, 1, 19, 10, 0, 0), 19.89, 102.14));

        var index = new PhotoIndex(Path.Combine(_root, PhotoIndex.FileName));
        var result = PhotoIndexer.Run(index, _root, false, GeoNamesGeocoder.FromLines(Cities, Admin1));

        Assert.True(result.Completed);
        Assert.Equal(4, result.Read);
        Assert.Equal(3, result.PlacesAssigned);

        Assert.Equal(@"Photos\2023\20230601_120000.jpg", Assert.Single(index.Search(new PhotoQuery("münchen")).Hits).RelativePath);
        Assert.Single(index.Search(new PhotoQuery("MUENCHEN")).Hits);           // ASCII spelling
        Assert.Equal(2, index.Search(new PhotoQuery("germany")).Total);        // English country name
        Assert.Equal(2, index.Search(new PhotoQuery("de")).Total);             // country code
        Assert.Single(index.Search(new PhotoQuery("Laos")).Hits);
        Assert.Single(index.Search(new PhotoQuery("luang")).Hits);             // place name
        Write(@"Photos\2007\2007-02-04_Cambodia_Dirtbikes (77).JPG", ExifJpeg.Create(null));
        PhotoIndexer.Run(index, _root, false, null);
        Assert.Single(index.Search(new PhotoQuery("cambodia")).Hits);          // only in the file name
        Assert.Equal(2, index.Search(new PhotoQuery(From: new DateTime(2024, 1, 1), To: new DateTime(2024, 12, 31))).Total);
        Assert.Single(index.Search(new PhotoQuery("Hesse", From: new DateTime(2024, 1, 1))).Hits);
        Assert.Equal(3, index.Search(new PhotoQuery(OnlyWithLocation: true)).Total);

        Assert.Equal([2024, 2023, 2007], index.Years().Select(y => y.Year));
        var stats = index.Stats();
        Assert.Equal((5, 3, 3, 2), (stats.Photos, stats.WithLocation, stats.FromExif, stats.FromFileName));
    }

    [Fact]
    public void Second_run_reads_only_new_files_and_drops_deleted_ones()
    {
        Write("Photos/2023/a.jpg", ExifJpeg.Create(new DateTime(2023, 1, 1)));
        var b = Write("Photos/2023/b.jpg", ExifJpeg.Create(new DateTime(2023, 1, 2)));
        var index = new PhotoIndex(Path.Combine(_root, PhotoIndex.FileName));
        PhotoIndexer.Run(index, _root, false, null);

        File.Delete(b);
        Write("Photos/2023/c.jpg", ExifJpeg.Create(new DateTime(2023, 1, 3)));
        var second = PhotoIndexer.Run(index, _root, false, null);

        Assert.Equal((1, 1, 1), (second.Read, second.Unchanged, second.Removed));
        Assert.Equal(2, index.Stats().Photos);
    }

    [Fact]
    public void Places_are_assigned_later_when_the_place_data_arrives()
    {
        Write("Photos/2023/a.jpg", ExifJpeg.Create(new DateTime(2023, 1, 1), 52.52, 13.40));
        var index = new PhotoIndex(Path.Combine(_root, PhotoIndex.FileName));
        PhotoIndexer.Run(index, _root, false, geocoder: null);
        Assert.Equal(0, index.Stats().WithPlace);

        var second = PhotoIndexer.Run(index, _root, false, GeoNamesGeocoder.FromLines(Cities, Admin1));

        Assert.Equal(0, second.Read);
        Assert.Equal(1, second.PlacesAssigned);
        Assert.Equal("Berlin", Assert.Single(index.Search(new PhotoQuery("berlin")).Hits).Place);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
