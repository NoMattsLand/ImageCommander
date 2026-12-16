namespace ImageCommander.Logic.Recognition;

/// <summary>What each filter list of Bilder ansehen still offers under the other chosen filters.
/// <paramref name="Persons"/> and <paramref name="Albums"/>: pictures per person or album id;
/// <paramref name="WithPeople"/>: pictures with any face.</summary>
public sealed record FacetCounts(
    List<YearCount> Years,
    List<PlaceCount> Places,
    Dictionary<long, int> Persons,
    Dictionary<long, int> Albums,
    int WithPeople);

/// <summary>Faceted filtering: every list counts the pictures that match all chosen filters except its own, so choosing
/// e.g. the year 2026 leaves only the places, people and albums that have pictures from 2026. Year and album are
/// alternatives (one or the other is chosen), so neither list is narrowed by the other.</summary>
public sealed partial class PhotoIndex
{
    public FacetCounts Facets(PhotoQuery query, int placeLimit = 300)
    {
        using var c = Open();

        var years = new List<YearCount>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT CAST(substr(photos.taken, 1, 4) AS INTEGER) AS y, COUNT(*) FROM photos
                WHERE {Condition(query, cmd, Skip.Dates | Skip.Album)} GROUP BY y ORDER BY y DESC
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read()) years.Add(new YearCount(r.GetInt32(0), r.GetInt32(1)));
        }

        var places = new List<PlaceCount>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT COALESCE(photos.city, photos.place) AS p, photos.country, COUNT(*) AS n FROM photos
                WHERE photos.place IS NOT NULL AND {Condition(query, cmd, Skip.Place)}
                GROUP BY p, photos.country ORDER BY n DESC LIMIT {Math.Max(1, placeLimit)}
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read()) places.Add(new PlaceCount(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt32(2)));
        }
        // the chosen place stays in the list even if it is not among the most photographed under the other filters
        if (query.Place is { } chosen && !places.Any(p => p.Place == chosen && p.Country == query.Country))
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"""
                SELECT COUNT(*) FROM photos
                WHERE photos.place IS NOT NULL AND {Condition(query with { Place = null }, cmd)}
                  AND COALESCE(photos.city, photos.place) = $chosen AND photos.country IS $chosenCountry
                """;
            cmd.Parameters.AddWithValue("$chosen", chosen);
            cmd.Parameters.AddWithValue("$chosenCountry", (object?)query.Country ?? DBNull.Value);
            places.Add(new PlaceCount(chosen, query.Country, Convert.ToInt32(cmd.ExecuteScalar())));
        }

        var persons = new Dictionary<long, int>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT f.person_id, COUNT(DISTINCT photos.path) FROM photos
                JOIN faces f ON f.crc = photos.crc AND f.size = photos.size
                WHERE f.person_id IS NOT NULL AND f.ignored = 0 AND {Condition(query, cmd, Skip.Person)}
                GROUP BY f.person_id
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read()) persons[r.GetInt64(0)] = r.GetInt32(1);
        }

        int withPeople;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"SELECT COUNT(*) FROM photos WHERE {WithPeopleCondition} AND {Condition(query, cmd, Skip.Person)}";
            withPeople = Convert.ToInt32(cmd.ExecuteScalar());
        }

        var albums = new Dictionary<long, int>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT ap.album_id, COUNT(*) FROM album_photos ap
                JOIN photos ON photos.path = ap.path
                WHERE {Condition(query, cmd, Skip.Album | Skip.Dates)}
                GROUP BY ap.album_id
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read()) albums[r.GetInt64(0)] = r.GetInt32(1);
        }

        return new FacetCounts(years, places, persons, albums, withPeople);
    }
}
