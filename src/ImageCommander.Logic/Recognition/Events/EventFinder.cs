using ImageCommander.Logic.Recognition.Similar;

namespace ImageCommander.Logic.Recognition.Events;

/// <summary>One picture as the event search sees it (from <see cref="PhotoIndex.TimelineItems"/>).</summary>
public sealed record TimelineItem(string RelativePath, DateTime Taken, double? Latitude, double? Longitude,
    string? City, string? Country, float? Aesthetic);

public enum EventKind
{
    /// <summary>Pictures taken away from home (more than <see cref="EventFinder.AwayKm"/>), one after the other.</summary>
    Trip,
    /// <summary>Many pictures within a few hours near home: a party, a birthday, an outing.</summary>
    Occasion,
}

public sealed record PhotoEvent(EventKind Kind, DateTime Start, DateTime End, string Title, IReadOnlyList<TimelineItem> Pictures, string? Place = null)
{
    /// <summary>Up to <paramref name="count"/> of the best rated pictures, spread over the event, in capture order.</summary>
    public List<TimelineItem> Covers(int count)
    {
        if (Pictures.Count <= count) return Pictures.ToList();
        // one from each equal slice of time: the best rated (or the middle one)
        var result = new List<TimelineItem>();
        for (int s = 0; s < count; s++)
        {
            int from = s * Pictures.Count / count, to = (s + 1) * Pictures.Count / count;
            var slice = Pictures.Skip(from).Take(Math.Max(1, to - from)).ToList();
            result.Add(slice.OrderByDescending(p => p.Aesthetic ?? 0).ThenBy(p => Math.Abs(slice.IndexOf(p) - slice.Count / 2)).First());
        }
        return result;
    }
}

/// <summary>Finds events in the archive: trips (pictures away from home) and occasions (many pictures within a few
/// hours). Home is where most pictures with a GPS position were taken. Pictures without GPS belong to the trip or
/// occasion around them in time.</summary>
public static class EventFinder
{
    /// <summary>Further from home than this counts as away.</summary>
    public const double AwayKm = 40;
    /// <summary>A trip continues as long as away pictures follow each other within this time.</summary>
    public static readonly TimeSpan TripGap = TimeSpan.FromHours(36);
    /// <summary>Pictures of an occasion follow each other within this time.</summary>
    public static readonly TimeSpan OccasionGap = TimeSpan.FromHours(2);
    /// <summary>Pictures without GPS take their place from a picture with GPS taken at most this far apart.</summary>
    public static readonly TimeSpan PlaceReach = TimeSpan.FromHours(12);

    public const int MinTripPictures = 5;
    public const int MinOccasionPictures = 15;

    /// <summary>Events, newest first.</summary>
    public static List<PhotoEvent> Find(IEnumerable<TimelineItem> items, CancellationToken ct = default)
    {
        var list = items.OrderBy(i => i.Taken).ToList();
        var home = FindHome(list);
        var away = AwayFlags(list, home);
        var homeCountry = list.Where(i => i.Country != null).GroupBy(i => i.Country!).MaxBy(g => g.Count())?.Key;

        var events = new List<PhotoEvent>();
        var inTrip = new bool[list.Count];

        // trips: runs of away pictures, broken by a picture at home or a long pause
        int start = -1, last = -1;
        void CloseTrip()
        {
            if (start < 0) return;
            var pictures = list.Skip(start).Take(last - start + 1).ToList();
            if (pictures.Count >= MinTripPictures)
            {
                for (int k = start; k <= last; k++) inTrip[k] = true;
                events.Add(new PhotoEvent(EventKind.Trip, pictures[0].Taken, pictures[^1].Taken, TripTitle(pictures, homeCountry), pictures, TripPlace(pictures, homeCountry)));
            }
            start = last = -1;
        }
        for (int i = 0; i < list.Count; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            switch (away[i])
            {
                case true when start >= 0 && list[i].Taken - list[last].Taken <= TripGap:
                    last = i;
                    break;
                case true:
                    CloseTrip();
                    start = last = i;
                    break;
                case false:
                    CloseTrip();
                    break;
                case null when start >= 0 && list[i].Taken - list[last].Taken <= TripGap:
                    last = i; // no position: still on the trip
                    break;
            }
        }
        CloseTrip();

        // occasions: many pictures close together, outside the trips
        var run = new List<TimelineItem>();
        void CloseOccasion()
        {
            if (run.Count >= MinOccasionPictures)
                events.Add(new PhotoEvent(EventKind.Occasion, run[0].Taken, run[^1].Taken, OccasionTitle(run), run.ToList(), MainCity(run)));
            run.Clear();
        }
        for (int i = 0; i < list.Count; i++)
        {
            if (inTrip[i]) { CloseOccasion(); continue; }
            // a date from the file name has no time of day (received WhatsApp pictures): no occasion
            if (list[i].Taken.TimeOfDay == TimeSpan.Zero) continue;
            if (run.Count > 0 && list[i].Taken - run[^1].Taken > OccasionGap) CloseOccasion();
            run.Add(list[i]);
        }
        CloseOccasion();

        return events.OrderByDescending(e => e.Start).ToList();
    }

    /// <summary>Centre of the 0.1° cell (about 10 km) with the most pictures; null if no picture has a position.</summary>
    public static (double Lat, double Lon)? FindHome(IReadOnlyList<TimelineItem> list)
    {
        var cells = list.Where(i => i.Latitude != null && i.Longitude != null)
            .GroupBy(i => (Math.Round(i.Latitude!.Value, 1), Math.Round(i.Longitude!.Value, 1)))
            .MaxBy(g => g.Count());
        return cells == null ? null : (cells.Average(i => i.Latitude!.Value), cells.Average(i => i.Longitude!.Value));
    }

    /// <summary>Per picture: away from home, at home, or unknown (no position and none close in time).</summary>
    private static bool?[] AwayFlags(IReadOnlyList<TimelineItem> list, (double Lat, double Lon)? home)
    {
        var flags = new bool?[list.Count];
        if (home is not { } h) return flags;
        for (int i = 0; i < list.Count; i++)
            if (list[i] is { Latitude: { } lat, Longitude: { } lon })
                flags[i] = SimilarPictures.DistanceKm(h.Lat, h.Lon, lat, lon) > AwayKm;

        // pictures without a position: like the nearest one in time with a position, if close enough
        var known = flags.Select((f, i) => (f, i)).Where(x => x.f != null).Select(x => x.i).ToList();
        if (known.Count == 0) return flags;
        int k = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (flags[i] != null) continue;
            while (k + 1 < known.Count && known[k + 1] < i) k++;
            int best = -1;
            var bestGap = TimeSpan.MaxValue;
            foreach (int j in new[] { known[k], k + 1 < known.Count ? known[k + 1] : known[k] })
            {
                var gap = (list[i].Taken - list[j].Taken).Duration();
                if (gap < bestGap) { bestGap = gap; best = j; }
            }
            if (best >= 0 && bestGap <= PlaceReach) flags[i] = flags[best];
        }
        return flags;
    }

    private static string TripTitle(IReadOnlyList<TimelineItem> pictures, string? homeCountry)
    {
        var cities = pictures.Where(p => p.City != null).GroupBy(p => p.City!).OrderByDescending(g => g.Count())
            .Take(3).Select(g => g.Key).ToList();
        var countries = pictures.Where(p => p.Country != null).GroupBy(p => p.Country!).OrderByDescending(g => g.Count())
            .Select(g => g.Key).Where(c => c != homeCountry).Take(3).ToList();
        var title = string.Join(", ", cities);
        if (countries.Count > 0) title += (title.Length > 0 ? " · " : "") + string.Join(", ", countries);
        return title.Length > 0 ? $"Reise: {title}" : "Reise";
    }

    private static string? MainCity(IReadOnlyList<TimelineItem> pictures) =>
        pictures.Where(p => p.City != null).GroupBy(p => p.City!).MaxBy(g => g.Count())?.Key;

    /// <summary>"Palma, Alcúdia (España)": the two main places, and the countries other than home.</summary>
    private static string? TripPlace(IReadOnlyList<TimelineItem> pictures, string? homeCountry)
    {
        var cities = pictures.Where(p => p.City != null).GroupBy(p => p.City!).OrderByDescending(g => g.Count())
            .Take(2).Select(g => g.Key).ToList();
        var countries = pictures.Where(p => p.Country != null).GroupBy(p => p.Country!).OrderByDescending(g => g.Count())
            .Select(g => g.Key).Where(c => c != homeCountry).Take(2).ToList();
        if (cities.Count == 0) return countries.Count > 0 ? string.Join(", ", countries) : null;
        return string.Join(", ", cities) + (countries.Count > 0 ? $" ({string.Join(", ", countries)})" : "");
    }

    /// <summary>A name for the album (and folder) of an event: date and place, e.g. "2024-08-10 bis 14.08. Palma,
    /// Alcúdia (España)" or "2024-09-14 Bretzenheim". Characters Windows does not allow in folder names are left out.</summary>
    public static string SuggestName(PhotoEvent e)
    {
        var de = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        var date = e.Start.Date == e.End.Date ? e.Start.ToString("yyyy-MM-dd")
            : e.Start.Year == e.End.Year ? $"{e.Start:yyyy-MM-dd} bis {e.End:dd.MM.}"
            : $"{e.Start:yyyy-MM-dd} bis {e.End:yyyy-MM-dd}";
        var what = e.Place ?? (e.Kind == EventKind.Trip ? "Reise" : e.Start.ToString("dddd", de));
        var name = $"{date} {what}";
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c.ToString(), "");
        return name.Trim();
    }

    private static string OccasionTitle(IReadOnlyList<TimelineItem> pictures)
    {
        var place = pictures.Where(p => p.City != null).GroupBy(p => p.City!).MaxBy(g => g.Count())?.Key;
        var day = pictures[0].Taken.ToString("dddd", System.Globalization.CultureInfo.GetCultureInfo("de-DE"));
        return place != null ? $"{day} in {place}" : day;
    }
}
