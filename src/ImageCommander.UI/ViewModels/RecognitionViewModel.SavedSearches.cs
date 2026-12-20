using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using ImageCommander.Logic.Recognition;

namespace ImageCommander.UI.ViewModels;

/// <summary>An entry of the "Gespeicherte Suchen" menu: a saved search (applies it), or a command, or a sub-menu.</summary>
public sealed class SavedSearchItem
{
    public SavedSearchItem(string name, ICommand? apply, string? description = null, IEnumerable<SavedSearchItem>? children = null)
    {
        Name = name;
        ApplyCommand = apply;
        Description = description;
        Children = children?.ToList() ?? [];
    }

    public string Name { get; }
    public ICommand? ApplyCommand { get; }
    public string? Description { get; }
    public IReadOnlyList<SavedSearchItem> Children { get; }
}

/// <summary>The filters of Bilder ansehen as stored for a saved search.</summary>
public sealed class SearchState
{
    public string? Text { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public bool OnlyWithLocation { get; set; }
    public long? PersonId { get; set; }
    public string? PersonName { get; set; }
    public long? PersonId2 { get; set; }
    public string? PersonName2 { get; set; }
    public bool WithPeople { get; set; }
    public long? AlbumId { get; set; }
    public string? AlbumName { get; set; }
    public string? Place { get; set; }
    public string? Country { get; set; }
    public int Quality { get; set; }
    public int MinStars { get; set; }
    /// <summary>Content search by text: embedded again when the search is applied.</summary>
    public string? ContentText { get; set; }
    /// <summary>Content search by pictures ("Ähnliche zeigen"): the averaged embedding.</summary>
    public float[]? ContentVector { get; set; }
    public string? ContentLabel { get; set; }
    public double[]? Area { get; set; }
    public string? AreaLabel { get; set; }
    /// <summary>"An diesem Tag": always today's calendar day when applied.</summary>
    public bool OnThisDay { get; set; }
}

/// <summary>Saved searches: the current filters under a name, applied again with one click. They work like albums
/// that fill themselves: new pictures that match show up too.</summary>
public sealed partial class RecognitionViewModel
{
    public ObservableCollection<SavedSearchItem> SavedSearches { get; } = new();

    private async Task RefreshSavedSearchesAsync()
    {
        var db = DatabasePath;
        List<SavedSearch> saved = [];
        if (File.Exists(db))
        {
            try { saved = await Task.Run(() => new PhotoIndex(db).SavedSearches()); }
            catch (Exception ex) { _main.Log($"Gespeicherte Suchen: {ex.Message}"); }
        }
        SavedSearches.Clear();
        SavedSearches.Add(new SavedSearchItem("Aktuelle Suche speichern…", new RelayCommand(() => _ = SaveCurrentSearchAsync(), () => ActiveFilters.Count > 0),
            "Die gewählten Filter unter einem Namen speichern; später kommen auch neue Bilder dazu, die passen"));
        foreach (var s in saved)
        {
            var search = s;
            SavedSearches.Add(new SavedSearchItem("   " + s.Name, new RelayCommand(() => _ = ApplySavedSearchAsync(search)), Describe(s.State)));
        }
        if (saved.Count > 0)
            SavedSearches.Add(new SavedSearchItem("Löschen", null, null,
                saved.Select(s => new SavedSearchItem(s.Name, new RelayCommand(() => _ = DeleteSavedSearchAsync(s))))));
    }

    private static string Describe(string json)
    {
        try
        {
            var s = JsonSerializer.Deserialize<SearchState>(json);
            if (s == null) return "";
            var parts = new List<string>();
            if (s.From != null || s.To != null) parts.Add($"{s.From:dd.MM.yyyy} – {s.To:dd.MM.yyyy}");
            if (s.AlbumName != null) parts.Add($"Album {s.AlbumName}");
            if (s.Place != null) parts.Add(s.Place);
            if (s.PersonName != null) parts.Add(s.PersonName2 != null ? $"{s.PersonName} + {s.PersonName2}" : s.PersonName);
            if (s.WithPeople) parts.Add("mit Personen");
            if (!string.IsNullOrWhiteSpace(s.Text)) parts.Add($"„{s.Text}“");
            if (s.ContentLabel != null) parts.Add($"Inhalt {s.ContentLabel}");
            if (s.AreaLabel != null) parts.Add($"Karte {s.AreaLabel}");
            if (s.OnThisDay) parts.Add("an diesem Tag");
            if (s.Quality > 0) parts.Add(s.Quality == 2 ? "die besten" : "gute");
            if (s.MinStars > 0) parts.Add($"ab {s.MinStars} ★");
            return string.Join(" · ", parts);
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private SearchState CurrentState() => new()
    {
        Text = string.IsNullOrWhiteSpace(PlaceText) ? null : PlaceText.Trim(),
        From = From, To = To, OnlyWithLocation = OnlyWithLocation,
        PersonId = _personId, PersonName = _personId != null ? _personName : null,
        PersonId2 = _personId2, PersonName2 = _personId2 != null ? _personName2 : null,
        WithPeople = _withPeople,
        AlbumId = _albumId, AlbumName = _albumId != null ? _albumName : null,
        Place = _place, Country = _placeCountry,
        Quality = (int)_qualityLevel, MinStars = _minStars,
        ContentText = _content != null && !_contentFromPictures ? ContentText.Trim() : null,
        ContentVector = _content != null && _contentFromPictures ? _contentVector : null,
        ContentLabel = _content != null ? _contentLabel : null,
        Area = _area is { } a ? [a.South, a.West, a.North, a.East] : null,
        AreaLabel = _area != null ? _areaLabel : null,
        OnThisDay = _onThisDay != null,
    };

    private async Task SaveCurrentSearchAsync()
    {
        var name = TextPrompt.Show("Suche speichern",
            "Name der Suche (sie erscheint unter „Gespeicherte Suchen“; ein vorhandener Name wird ersetzt):",
            string.Join(", ", ActiveFilters.Select(f => f.Label)))?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        var json = JsonSerializer.Serialize(CurrentState());
        var db = DatabasePath;
        try
        {
            await Task.Run(() => new PhotoIndex(db).SaveSearch(name, json));
            ResultText = $"Suche „{name}“ gespeichert.";
        }
        catch (Exception ex)
        {
            ResultText = $"Suche konnte nicht gespeichert werden: {ex.Message}";
        }
        await RefreshSavedSearchesAsync();
    }

    private async Task DeleteSavedSearchAsync(SavedSearch search)
    {
        if (MessageBox.Show($"Gespeicherte Suche „{search.Name}“ löschen? Die Bilder bleiben unverändert.", "Gespeicherte Suchen",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var db = DatabasePath;
        await Task.Run(() => new PhotoIndex(db).DeleteSavedSearch(search.Id));
        await RefreshSavedSearchesAsync();
    }

    private async Task ApplySavedSearchAsync(SavedSearch search)
    {
        SearchState? s;
        try { s = JsonSerializer.Deserialize<SearchState>(search.State); }
        catch (JsonException) { s = null; }
        if (s == null) { ResultText = $"Die Suche „{search.Name}“ ist beschädigt."; return; }

        ClearAllFilters(keepGps: false);
        _placeText = s.Text ?? "";
        _from = s.From; _to = s.To;
        _onlyWithLocation = s.OnlyWithLocation;
        _personId = s.PersonId; _personName = s.PersonName ?? "";
        _personId2 = s.PersonId2; _personName2 = s.PersonName2 ?? "";
        _withPeople = s.WithPeople;
        _albumId = s.AlbumId; _albumName = s.AlbumName ?? "";
        _place = s.Place; _placeCountry = s.Country;
        _qualityLevel = (QualityLevel)Math.Clamp(s.Quality, 0, 2);
        _minStars = s.MinStars;
        if (s.Area is { Length: 4 } a) { _area = new GeoArea(a[0], a[1], a[2], a[3]); _areaLabel = s.AreaLabel ?? "Ausschnitt"; }
        if (s.OnThisDay) _onThisDay = DateTime.Today;
        // people or albums deleted since are dropped
        if (_personId is { } p && _personInfos.All(i => i.Id != p)) _personId = null;
        if (_personId2 is { } p2 && _personInfos.All(i => i.Id != p2)) _personId2 = null;
        if (_albumId is { } al && _albumInfos.All(i => i.Id != al)) _albumId = null;
        UpdateStars();
        foreach (var name in new[] { nameof(PlaceText), nameof(From), nameof(To), nameof(OnlyWithLocation), nameof(QualityIndex) })
            OnPropertyChanged(name);
        SyncSelection();

        if (s.ContentVector is { Length: > 0 } v)
            await ApplyContentAsync(v, s.ContentLabel ?? "ähnliche Bilder", fromPictures: true);
        else if (!string.IsNullOrWhiteSpace(s.ContentText))
        {
            ContentText = s.ContentText;
            await SearchContentAsync();
        }
        else await SearchAsync();
    }
}
