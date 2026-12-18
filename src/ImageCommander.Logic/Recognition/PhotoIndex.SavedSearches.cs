using Microsoft.Data.Sqlite;

namespace ImageCommander.Logic.Recognition;

/// <param name="State">The filters as the app stores them (JSON); the index does not read it.</param>
public sealed record SavedSearch(long Id, string Name, string State);

/// <summary>Saved searches ("smart albums"): a named set of filters. Being filters, not a list of pictures, they also
/// show pictures added later, e.g. by the next sync.</summary>
public sealed partial class PhotoIndex
{
    private static void CreateSavedSearchTable(SqliteConnection c) => Execute(c, """
        CREATE TABLE IF NOT EXISTS saved_searches (
            id    INTEGER PRIMARY KEY,
            name  TEXT NOT NULL UNIQUE COLLATE NOCASE,
            state TEXT NOT NULL
        );
        """);

    public List<SavedSearch> SavedSearches()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, state FROM saved_searches ORDER BY name COLLATE NOCASE";
        var list = new List<SavedSearch>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new SavedSearch(r.GetInt64(0), r.GetString(1), r.GetString(2)));
        return list;
    }

    /// <summary>Saves the search under this name; a search of the same name is replaced.</summary>
    public long SaveSearch(string name, string state)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO saved_searches (name, state) VALUES ($name, $state)
            ON CONFLICT(name) DO UPDATE SET state = excluded.state;
            SELECT id FROM saved_searches WHERE name = $name;
            """;
        cmd.Parameters.AddWithValue("$name", name.Trim());
        cmd.Parameters.AddWithValue("$state", state);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public void DeleteSavedSearch(long id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM saved_searches WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }
}
