using System.Globalization;
using System.IO.Compression;

namespace ImageCommander.Logic.Recognition;

/// <summary>A place name for a GPS position.</summary>
/// <param name="Place">Nearest populated place (town, village or city district).</param>
/// <param name="City">Nearest larger city (≥ 100,000 inhabitants) within 25 km, if any and different from <paramref name="Place"/>.</param>
/// <param name="Region">State/province, e.g. "Bayern".</param>
/// <param name="CountryCode">ISO code, e.g. "DE".</param>
/// <param name="Country">Country name in the Windows display language.</param>
/// <param name="CountryEnglish">English country name, so both "Deutschland" and "Germany" find it.</param>
public sealed record GeoPlace(string Place, string PlaceAscii, string? City, string? Region, string CountryCode,
    string Country, string CountryEnglish, double DistanceKm);

/// <summary>
/// Offline reverse geocoding with the free GeoNames data (cities1000: every place with at least 1,000
/// inhabitants, CC BY 4.0, https://www.geonames.org). Nothing leaves the PC except the one-time download.
/// </summary>
public sealed class GeoNamesGeocoder
{
    public const string CitiesUrl = "https://download.geonames.org/export/dump/cities1000.zip";
    public const string Admin1Url = "https://download.geonames.org/export/dump/admin1CodesASCII.txt";
    public const string CitiesFile = "cities1000.txt";
    public const string Admin1File = "admin1CodesASCII.txt";
    public const string Attribution = "Ortsdaten: GeoNames (geonames.org), CC BY 4.0";

    private const int CityPopulation = 100_000;
    private const double CityRadiusKm = 25;
    private const double MaxPlaceDistanceKm = 300;

    private readonly struct Entry(float lat, float lon, int population, bool isSection, string name, string ascii, string countryCode, string admin1)
    {
        public readonly float Lat = lat, Lon = lon;
        public readonly int Population = population;
        public readonly bool IsSection = isSection;
        public readonly string Name = name, Ascii = ascii, CountryCode = countryCode, Admin1 = admin1;
    }

    private readonly List<Entry> _entries = new();
    private readonly Dictionary<int, List<int>> _grid = new();
    private readonly Dictionary<string, string> _admin1 = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Local, string English)> _countries = new(StringComparer.Ordinal);

    public int Count => _entries.Count;

    private GeoNamesGeocoder() { }

    public static bool IsAvailable(string directory) => File.Exists(Path.Combine(directory, CitiesFile));

    /// <summary>Loads the data from <paramref name="directory"/>; null if it has not been downloaded yet.</summary>
    public static GeoNamesGeocoder? TryLoad(string directory)
    {
        var cities = Path.Combine(directory, CitiesFile);
        if (!File.Exists(cities)) return null;

        var geo = new GeoNamesGeocoder();
        var admin1 = Path.Combine(directory, Admin1File);
        if (File.Exists(admin1))
        {
            foreach (var line in File.ReadLines(admin1))
            {
                var f = line.Split('\t');
                if (f.Length >= 2) geo._admin1[f[0]] = f[1];
            }
        }

        foreach (var line in File.ReadLines(cities))
        {
            // geonameid, name, asciiname, alternatenames, latitude, longitude, feature class, feature code,
            // country code, cc2, admin1, admin2, admin3, admin4, population, ...
            var f = line.Split('\t');
            if (f.Length < 15) continue;
            if (!float.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ||
                !float.TryParse(f[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)) continue;
            int.TryParse(f[14], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pop);
            geo.Add(new Entry(lat, lon, pop, f[7] == "PPLX", f[1], f[2], f[8], f[10]));
        }
        return geo;
    }

    /// <summary>For tests: build from in-memory lines in the GeoNames format.</summary>
    public static GeoNamesGeocoder FromLines(IEnumerable<string> cityLines, IEnumerable<string>? admin1Lines = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ic-geo-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, CitiesFile), cityLines);
            if (admin1Lines != null) File.WriteAllLines(Path.Combine(dir, Admin1File), admin1Lines);
            return TryLoad(dir)!;
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, true); } catch { }
        }
    }

    private void Add(Entry e)
    {
        int index = _entries.Count;
        _entries.Add(e);
        var key = CellKey(CellLat(e.Lat), CellLon(e.Lon));
        if (!_grid.TryGetValue(key, out var list)) _grid[key] = list = new List<int>();
        list.Add(index);
    }

    public GeoPlace? Lookup(double lat, double lon)
    {
        var placeIdx = Nearest(lat, lon, _ => true, MaxPlaceDistanceKm, out var placeKm);
        if (placeIdx < 0) return null;
        var place = _entries[placeIdx];

        string? city = null;
        var cityIdx = Nearest(lat, lon, e => e.Population >= CityPopulation && !e.IsSection, CityRadiusKm, out _);
        if (cityIdx >= 0 && cityIdx != placeIdx && _entries[cityIdx].Name != place.Name)
            city = _entries[cityIdx].Name;

        _admin1.TryGetValue($"{place.CountryCode}.{place.Admin1}", out var region);
        var (country, countryEn) = CountryNames(place.CountryCode);
        return new GeoPlace(place.Name, place.Ascii, city, region, place.CountryCode, country, countryEn, Math.Round(placeKm, 1));
    }

    private (string Local, string English) CountryNames(string code)
    {
        lock (_countries)
        {
            if (_countries.TryGetValue(code, out var names)) return names;
            try
            {
                var r = new RegionInfo(code);
                names = (r.DisplayName, r.EnglishName);
            }
            catch (ArgumentException)
            {
                names = (code, code);
            }
            _countries[code] = names;
            return names;
        }
    }

    /// <summary>Searches the 1°×1° grid in growing rings until the best hit is provably the nearest.</summary>
    private int Nearest(double lat, double lon, Func<Entry, bool> filter, double maxKm, out double bestKm)
    {
        int best = -1;
        bestKm = double.MaxValue;
        int cLat = CellLat(lat), cLon = CellLon(lon);

        for (int r = 0; r <= 12; r++)
        {
            for (int dLat = -r; dLat <= r; dLat++)
            {
                int la = cLat + dLat;
                if (la < -90 || la > 89) continue;
                for (int dLon = -r; dLon <= r; dLon++)
                {
                    if (Math.Abs(dLat) != r && Math.Abs(dLon) != r) continue; // ring only
                    if (!_grid.TryGetValue(CellKey(la, cLon + dLon), out var cell)) continue;
                    foreach (var i in cell)
                    {
                        var e = _entries[i];
                        if (!filter(e)) continue;
                        var km = DistanceKm(lat, lon, e.Lat, e.Lon);
                        if (km < bestKm) { bestKm = km; best = i; }
                    }
                }
            }

            // Everything closer than this has been looked at.
            var covered = r * 111.32 * Math.Cos(Math.Min(89.0, Math.Abs(lat) + r) * Math.PI / 180);
            if (best >= 0 && bestKm <= covered) break;
            if (covered > maxKm) break;
        }

        return best >= 0 && bestKm <= maxKm ? best : -1;
    }

    private static int CellLat(double lat) => (int)Math.Floor(lat);
    private static int CellLon(double lon) => (int)Math.Floor(lon);
    private static int CellKey(int lat, int lon) => (lat + 90) * 360 + (((lon + 180) % 360 + 360) % 360);

    public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371.0;
        double dLat = (lat2 - lat1) * Math.PI / 180, dLon = (lon2 - lon1) * Math.PI / 180;
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                   Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    /// <summary>Downloads the GeoNames files (about 10 MB) into <paramref name="directory"/>.</summary>
    public static async Task DownloadAsync(string directory, Action<string>? status = null, CancellationToken ct = default)
    {
        System.IO.Directory.CreateDirectory(directory);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ImageCommander/1.0");

        status?.Invoke("Lade Regionsnamen…");
        var admin1 = await http.GetStringAsync(Admin1Url, ct);
        await File.WriteAllTextAsync(Path.Combine(directory, Admin1File + ".tmp"), admin1, ct);

        var zipPath = Path.Combine(directory, "cities1000.zip.tmp");
        using (var response = await http.GetAsync(CitiesUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var target = File.Create(zipPath);
            var buffer = new byte[81920];
            long done = 0, lastReport = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (done - lastReport > 256 * 1024)
                {
                    lastReport = done;
                    status?.Invoke(total is > 0 ? $"Lade Ortsdaten… {done * 100 / total.Value} %" : $"Lade Ortsdaten… {done / 1024 / 1024} MB");
                }
            }
        }

        status?.Invoke("Entpacke Ortsdaten…");
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            var entry = zip.GetEntry(CitiesFile) ?? throw new InvalidDataException($"{CitiesFile} fehlt im Download.");
            entry.ExtractToFile(Path.Combine(directory, CitiesFile + ".tmp"), overwrite: true);
        }
        File.Delete(zipPath);

        File.Move(Path.Combine(directory, Admin1File + ".tmp"), Path.Combine(directory, Admin1File), overwrite: true);
        File.Move(Path.Combine(directory, CitiesFile + ".tmp"), Path.Combine(directory, CitiesFile), overwrite: true);
    }
}
