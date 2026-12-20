using ImageCommander.Logic.Recognition.Similar;

namespace ImageCommander.Logic.Recognition.Events;

/// <summary>A place on a route: where pictures were taken one after another (within a few km), or home.</summary>
public sealed record RouteStop(double Lat, double Lon, DateTime Arrive, DateTime Leave, string? Place, int Pictures,
    string? Cover, bool IsHome, string? Trip);

/// <summary>Turns trips (from <see cref="EventFinder"/>) into a route for the map: home, the places of the first trip
/// in the order they were visited, home, the places of the next trip, …</summary>
public static class TripRoute
{
    /// <summary>Pictures closer than this to the current place belong to it.</summary>
    public const double StopKm = 3;

    public static List<RouteStop> Build(IEnumerable<PhotoEvent> trips, (double Lat, double Lon)? home)
    {
        var stops = new List<RouteStop>();
        foreach (var trip in trips.OrderBy(t => t.Start))
        {
            if (home is { } h) stops.Add(new RouteStop(h.Lat, h.Lon, trip.Start, trip.Start, "Zu Hause", 0, null, true, null));
            var group = new List<TimelineItem>();
            foreach (var p in trip.Pictures.Where(p => p.Latitude != null && p.Longitude != null).OrderBy(p => p.Taken))
            {
                if (group.Count > 0)
                {
                    var (lat, lon) = Centre(group);
                    if (SimilarPictures.DistanceKm(lat, lon, p.Latitude!.Value, p.Longitude!.Value) > StopKm)
                    {
                        stops.Add(ToStop(group, trip.Title));
                        group = [];
                    }
                }
                group.Add(p);
            }
            if (group.Count > 0) stops.Add(ToStop(group, trip.Title));
            if (home is { } h2) stops.Add(new RouteStop(h2.Lat, h2.Lon, trip.End, trip.End, "Zu Hause", 0, null, true, null));
        }
        return MergeNeighbours(stops);
    }

    private static (double Lat, double Lon) Centre(List<TimelineItem> group) =>
        (group.Average(p => p.Latitude!.Value), group.Average(p => p.Longitude!.Value));

    private static RouteStop ToStop(List<TimelineItem> group, string trip)
    {
        var (lat, lon) = Centre(group);
        var place = group.Where(p => p.City != null).GroupBy(p => p.City!).MaxBy(g => g.Count())?.Key;
        var cover = group.OrderByDescending(p => p.Aesthetic ?? 0).First().RelativePath;
        return new RouteStop(lat, lon, group[0].Taken, group[^1].Taken, place, group.Count, cover, false, trip.Replace("Reise: ", ""));
    }

    /// <summary>Two stops after each other at the same place become one (home between two trips; back at the
    /// hotel after a day out).</summary>
    private static List<RouteStop> MergeNeighbours(List<RouteStop> stops)
    {
        var result = new List<RouteStop>();
        foreach (var s in stops)
        {
            if (result.Count > 0 && result[^1] is var last
                && SimilarPictures.DistanceKm(last.Lat, last.Lon, s.Lat, s.Lon) <= StopKm && last.IsHome == s.IsHome)
            {
                int n = last.Pictures + s.Pictures;
                result[^1] = last with
                {
                    Lat = n == 0 ? last.Lat : (last.Lat * last.Pictures + s.Lat * s.Pictures) / n,
                    Lon = n == 0 ? last.Lon : (last.Lon * last.Pictures + s.Lon * s.Pictures) / n,
                    Leave = s.Leave,
                    Pictures = n,
                    Place = last.Place ?? s.Place,
                    Cover = last.Cover ?? s.Cover,
                    Trip = last.Trip ?? s.Trip,
                };
            }
            else result.Add(s);
        }
        return result;
    }
}
