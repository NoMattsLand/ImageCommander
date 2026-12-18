using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using ImageCommander.Logic.Recognition;

namespace ImageCommander.UI.ViewModels;

/// <summary>An entry of the year, place or person list. Selecting it applies the filter; it is shown selected
/// exactly while its filter is the active one.</summary>
public sealed class FilterItem(string label, string count, Action apply, Func<bool> isActive)
{
    public string Label { get; } = label;
    public string Count { get; } = count;
    public ICommand ApplyCommand { get; } = new RelayCommand(apply);
    public bool IsActive => isActive();
}

/// <summary>A chosen filter in the bar above the pictures, numbered in the order it was chosen; ✕ removes it.</summary>
public sealed class ActiveFilter(int number, string kind, string label, Action remove)
{
    public string Number { get; } = number.ToString(CultureInfo.InvariantCulture);
    public string Kind { get; } = kind;
    public string Label { get; } = label;
    public ICommand RemoveCommand { get; } = new RelayCommand(remove);
}

/// <summary>Filters of Bilder ansehen, chosen one after the other: each list only offers what still has pictures
/// under the filters chosen so far (e.g. after the year 2026 only places, people and albums with pictures from 2026).
/// Year and album are alternatives.</summary>
public sealed partial class RecognitionViewModel
{
    private enum FilterKind { Dates, Album, Place, Person, Text, Gps, Quality, Stars, Content, Area, OnThisDay }

    /// <summary>The active filters in the order they were chosen.</summary>
    private readonly List<FilterKind> _order = [];
    private List<PersonInfo> _personInfos = [];
    private int _facetVersion;

    public ObservableCollection<FilterItem> Years { get; } = new();
    public ObservableCollection<FilterItem> Places { get; } = new();
    public ObservableCollection<FilterItem> Persons { get; } = new();
    public ObservableCollection<ActiveFilter> ActiveFilters { get; } = new();

    public bool HasActiveFilters => ActiveFilters.Count > 0;
    public bool HasNoActiveFilters => ActiveFilters.Count == 0;

    public ICommand ResetCommand { get; private set; } = null!;

    private void InitFilters()
    {
        ResetCommand = new RelayCommand(() =>
        {
            ClearAllFilters(keepGps: false);
            _ = SearchAsync();
        });
    }

    private void ClearAllFilters(bool keepGps)
    {
        _placeText = ""; _from = null; _to = null; _place = null; _placeCountry = null; _personId = null; _withPeople = false; _albumId = null;
        _personId2 = null; _content = null; _contentText = ""; _area = null; _onThisDay = null;
        OnPropertyChanged(nameof(ContentText));
        if (!keepGps) _onlyWithLocation = false;
        _qualityLevel = QualityLevel.All;
        OnPropertyChanged(nameof(QualityIndex));
        _minStars = 0;
        UpdateStars();
        _order.Clear();
        OnPropertyChanged(nameof(PlaceText)); OnPropertyChanged(nameof(From)); OnPropertyChanged(nameof(To)); OnPropertyChanged(nameof(OnlyWithLocation));
        SyncSelection();
    }

    // ---- the filters ----------------------------------------------------------------------

    private string _placeText = "";
    /// <summary>Free text: place, city, region, country or part of the file name.</summary>
    public string PlaceText { get => _placeText; set => Set(ref _placeText, value); }

    private DateTime? _from;
    /// <summary>Start of the time span; setting a date drops the album (year and album are alternatives).</summary>
    public DateTime? From { get => _from; set { if (Set(ref _from, value)) DatesChanged(); } }

    private DateTime? _to;
    public DateTime? To { get => _to; set { if (Set(ref _to, value)) DatesChanged(); } }

    private void DatesChanged()
    {
        if ((_from != null || _to != null) && _albumId != null) _albumId = null;
        SyncSelection();
    }

    private bool _onlyWithLocation;
    public bool OnlyWithLocation { get => _onlyWithLocation; set { if (Set(ref _onlyWithLocation, value)) _ = SearchAsync(); } }

    private string? _place, _placeCountry;

    private long? _personId;
    private string _personName = "";
    private long? _personId2; // "zusammen mit": pictures showing both
    private string _personName2 = "";
    private GeoArea? _area;
    private string _areaLabel = "";
    private DateTime? _onThisDay;
    private bool _withPeople; // "Mit Personen": any face, instead of one person

    private FilterItem? _selectedYear;
    /// <summary>Selected entry of the year list; selecting one applies its date filter.</summary>
    public FilterItem? SelectedYear
    {
        get => _selectedYear;
        set
        {
            if (value != null && !value.IsActive) value.ApplyCommand.Execute(null);
            SyncSelection();
        }
    }

    private FilterItem? _selectedPlace;
    public FilterItem? SelectedPlace
    {
        get => _selectedPlace;
        set
        {
            if (value != null && !value.IsActive) value.ApplyCommand.Execute(null);
            SyncSelection();
        }
    }

    private FilterItem? _selectedPerson;
    public FilterItem? SelectedPerson
    {
        get => _selectedPerson;
        set
        {
            if (value != null && !value.IsActive) value.ApplyCommand.Execute(null);
            SyncSelection();
        }
    }

    /// <summary>Shows all pictures of a person (from the Personen tab): the person becomes the first filter.</summary>
    public void ShowPerson(long personId, string name)
    {
        ClearAllFilters(keepGps: true);
        _personId = personId;
        _personName = name;
        SyncSelection();
        _ = SearchAsync();
    }

    /// <summary>Shows the pictures on which both people are (from the Personen tab).</summary>
    public void ShowPersons(long personId, string name, long otherId, string otherName)
    {
        ClearAllFilters(keepGps: true);
        (_personId, _personName, _personId2, _personName2) = (personId, name, otherId, otherName);
        SyncSelection();
        _ = SearchAsync();
    }

    /// <summary>Shows the pictures taken in a map area (from the Karte tab); all other filters are removed.</summary>
    public void ShowArea(GeoArea area, string label)
    {
        ClearAllFilters(keepGps: false);
        _area = area;
        _areaLabel = label;
        SyncSelection();
        _ = SearchAsync();
    }

    /// <summary>Shows a time span (from the Ereignisse tab); all other filters are removed.</summary>
    public void ShowTimeSpan(DateTime from, DateTime to)
    {
        ClearAllFilters(keepGps: false);
        _from = from.Date;
        _to = to.Date;
        OnPropertyChanged(nameof(From)); OnPropertyChanged(nameof(To));
        SyncSelection();
        _ = SearchAsync();
    }

    /// <summary>Pictures taken on today's calendar day in earlier years.</summary>
    public void ShowOnThisDay()
    {
        ClearAllFilters(keepGps: false);
        _onThisDay = DateTime.Today;
        SyncSelection();
        _ = SearchAsync();
    }

    /// <summary>Marks the list entries that match the current filter (none if the dates were typed by hand and match no year).</summary>
    private void SyncSelection()
    {
        var year = Years.FirstOrDefault(i => i.IsActive);
        if (!ReferenceEquals(year, _selectedYear)) { _selectedYear = year; OnPropertyChanged(nameof(SelectedYear)); }
        var place = Places.FirstOrDefault(i => i.IsActive);
        if (!ReferenceEquals(place, _selectedPlace)) { _selectedPlace = place; OnPropertyChanged(nameof(SelectedPlace)); }
        var person = Persons.FirstOrDefault(i => i.IsActive);
        if (!ReferenceEquals(person, _selectedPerson)) { _selectedPerson = person; OnPropertyChanged(nameof(SelectedPerson)); }
        var album = Albums.FirstOrDefault(i => i.IsActive);
        if (!ReferenceEquals(album, _selectedAlbum)) { _selectedAlbum = album; OnPropertyChanged(nameof(SelectedAlbum)); }
        OnPropertyChanged(nameof(IsAlbumFilterActive));
        OnPropertyChanged(nameof(RemoveFromAlbumHeader));
        OnPropertyChanged(nameof(SyncAlbumsText));
    }

    private PhotoQuery CurrentQuery(int limit) => new(PlaceText, From, To, OnlyWithLocation, limit, _personId,
        _main.Viewer.OldestFirst && !_main.Viewer.BestFirst, _albumId, _place, _placeCountry, _withPeople,
        _qualityLevel, _main.Viewer.BestFirst, _minStars, _content, _area, _onThisDay, _personId2);

    // ---- order of the chosen filters ------------------------------------------------------

    private HashSet<FilterKind> ActiveKinds()
    {
        var kinds = new HashSet<FilterKind>();
        if (From != null || To != null) kinds.Add(FilterKind.Dates);
        if (_albumId != null) kinds.Add(FilterKind.Album);
        if (_place != null) kinds.Add(FilterKind.Place);
        if (_personId != null || _withPeople) kinds.Add(FilterKind.Person);
        if (!string.IsNullOrWhiteSpace(PlaceText)) kinds.Add(FilterKind.Text);
        if (OnlyWithLocation) kinds.Add(FilterKind.Gps);
        if (_qualityLevel != QualityLevel.All) kinds.Add(FilterKind.Quality);
        if (_minStars > 0) kinds.Add(FilterKind.Stars);
        if (_content != null) kinds.Add(FilterKind.Content);
        if (_area != null) kinds.Add(FilterKind.Area);
        if (_onThisDay != null) kinds.Add(FilterKind.OnThisDay);
        return kinds;
    }

    /// <summary>Brings the order up to date: filters no longer set leave it, new ones are added at the end. Swapping
    /// year for album (or back) keeps the position.</summary>
    private void UpdateOrder()
    {
        var active = ActiveKinds();
        foreach (var (a, b) in new[] { (FilterKind.Dates, FilterKind.Album), (FilterKind.Album, FilterKind.Dates) })
            if (!active.Contains(a) && _order.IndexOf(a) is >= 0 and var i && active.Contains(b) && !_order.Contains(b))
                _order[i] = b;
        _order.RemoveAll(k => !active.Contains(k));
        foreach (var k in Enum.GetValues<FilterKind>())
            if (active.Contains(k) && !_order.Contains(k)) _order.Add(k);

        ActiveFilters.Clear();
        int n = 1;
        foreach (var k in _order)
        {
            var (kind, label) = k switch
            {
                FilterKind.Dates => (IsWholeYear ? "Jahr" : "Zeitraum", DateLabel),
                FilterKind.Album => ("Album", _albumName),
                FilterKind.Place => ("Ort", PlaceLabel),
                FilterKind.Person => _withPeople ? ("", "Mit Personen")
                    : _personId2 != null ? ("Personen", $"{_personName} + {_personName2}") : ("Person", _personName),
                FilterKind.Content => ("Inhalt", _contentLabel),
                FilterKind.Area => ("Karte", _areaLabel),
                FilterKind.OnThisDay => ("", $"An diesem Tag ({_onThisDay:dd.MM.}) in früheren Jahren"),
                FilterKind.Text => ("Suche", $"„{PlaceText.Trim()}“"),
                FilterKind.Quality => ("Qualität", QualityLabel),
                FilterKind.Stars => ("Bewertung", $"ab {_minStars} von 10 ★"),
                _ => ("", "nur mit GPS"),
            };
            var kindToRemove = k;
            ActiveFilters.Add(new ActiveFilter(n++, kind, label, () => RemoveFilter(kindToRemove)));
        }
        OnPropertyChanged(nameof(HasActiveFilters));
        OnPropertyChanged(nameof(HasNoActiveFilters));
    }

    private void RemoveFilter(FilterKind kind)
    {
        switch (kind)
        {
            case FilterKind.Dates: _from = _to = null; OnPropertyChanged(nameof(From)); OnPropertyChanged(nameof(To)); break;
            case FilterKind.Album: _albumId = null; break;
            case FilterKind.Place: _place = _placeCountry = null; break;
            case FilterKind.Person: _personId = null; _personId2 = null; _withPeople = false; break;
            case FilterKind.Content: _content = null; _contentText = ""; OnPropertyChanged(nameof(ContentText)); break;
            case FilterKind.Area: _area = null; break;
            case FilterKind.OnThisDay: _onThisDay = null; break;
            case FilterKind.Text: _placeText = ""; OnPropertyChanged(nameof(PlaceText)); break;
            case FilterKind.Gps: _onlyWithLocation = false; OnPropertyChanged(nameof(OnlyWithLocation)); break;
            case FilterKind.Quality: _qualityLevel = QualityLevel.All; OnPropertyChanged(nameof(QualityIndex)); break;
            case FilterKind.Stars: _minStars = 0; UpdateStars(); break;
        }
        SyncSelection();
        _ = SearchAsync();
    }

    private bool IsWholeYear => From is { } f && To is { } t && f.Month == 1 && f.Day == 1 && t.Year == f.Year && t.Month == 12 && t.Day == 31;

    private string DateLabel => (From, To) switch
    {
        ({ } f, _) when IsWholeYear => f.Year.ToString(CultureInfo.InvariantCulture),
        ({ } f, { } t) => $"{f:dd.MM.yyyy} – {t:dd.MM.yyyy}",
        ({ } f, null) => $"ab {f:dd.MM.yyyy}",
        (null, { } t) => $"bis {t:dd.MM.yyyy}",
        _ => "",
    };

    private string PlaceLabel => _placeCountry != null ? $"{_place}, {_placeCountry}" : _place ?? "";

    private string ScopeText => _order.Count == 0 ? "in allen Bildern" : "für die gewählten Filter";

    // ---- lists ----------------------------------------------------------------------------

    /// <summary>Reloads the people and albums (e.g. after people were named) and the filter lists.</summary>
    public async Task RefreshAsync()
    {
        var (person, album) = (_personId, _albumId);
        await RefreshListsAsync();
        if (person != _personId || album != _albumId) await SearchAsync(); // the chosen one is gone
        else await UpdateFacetsAsync();
    }

    /// <summary>Reads the statistics, people and albums; the lists themselves follow with the next filter counts.</summary>
    private async Task RefreshListsAsync()
    {
        var db = DatabasePath;
        if (!File.Exists(db)) return;
        try
        {
            var (stats, persons, albums, quality) = await Task.Run(() =>
            {
                var index = new PhotoIndex(db);
                return (index.Stats(), index.Persons(), index.Albums(), index.QualityStatistics());
            });
            _qualityStats = quality;
            UpdateQualityStatus();

            Stats = $"{stats.Photos:N0} Bilder im Index  ·  {stats.WithLocation:N0} mit GPS ({stats.WithPlace:N0} mit Ort)  ·  " +
                    $"Zeit aus Kamera {stats.FromExif:N0}, Dateiname {stats.FromFileName:N0}, Dateidatum {stats.FromFileDate:N0}";

            _personInfos = persons;
            if (_personId is { } current && persons.FirstOrDefault(p => p.Id == current) is { } still) _personName = still.Name;
            else _personId = null; // deleted or merged
            FillAlbums(albums);
        }
        catch (Exception ex)
        {
            Stats = $"Index kann nicht gelesen werden: {ex.Message}";
        }
    }

    /// <summary>Counts, for every list, what is left under the other chosen filters, and fills the lists.</summary>
    private async Task UpdateFacetsAsync()
    {
        var db = DatabasePath;
        if (!File.Exists(db)) return;
        var version = ++_facetVersion;
        var query = CurrentQuery(1);
        FacetCounts facets;
        try
        {
            facets = await Task.Run(() => new PhotoIndex(db).Facets(query));
        }
        catch (Exception ex)
        {
            Stats = $"Index kann nicht gelesen werden: {ex.Message}";
            return;
        }
        if (version != _facetVersion) return; // a newer filter is already being counted
        FillLists(facets);
    }

    private void FillLists(FacetCounts facets)
    {
        Years.Clear();
        Years.Add(new FilterItem("Alle Jahre", facets.Years.Sum(y => y.Count).ToString("N0"),
            () => { From = null; To = null; _ = SearchAsync(); }, () => From == null && To == null));
        foreach (var y in facets.Years)
        {
            var year = y.Year;
            Years.Add(new FilterItem(year.ToString(CultureInfo.InvariantCulture), y.Count.ToString("N0"), () =>
            {
                From = new DateTime(year, 1, 1);
                To = new DateTime(year, 12, 31);
                _ = SearchAsync();
            }, () => From == new DateTime(year, 1, 1) && To == new DateTime(year, 12, 31)));
        }

        Places.Clear();
        if (facets.Places.Count > 0)
            Places.Add(new FilterItem("Alle Orte", "", () => { _place = _placeCountry = null; SyncSelection(); _ = SearchAsync(); }, () => _place == null));
        foreach (var p in facets.Places)
        {
            var (name, country) = (p.Place, p.Country);
            Places.Add(new FilterItem(country != null ? $"{name}, {country}" : name, p.Count.ToString("N0"), () =>
            {
                _place = name;
                _placeCountry = country;
                SyncSelection();
                _ = SearchAsync();
            }, () => _place == name && _placeCountry == country));
        }

        Persons.Clear();
        if (facets.WithPeople > 0 || _withPeople || _personInfos.Any(p => p.Photos > 0))
        {
            Persons.Add(new FilterItem("Alle Bilder", "", () => { _personId = null; _withPeople = false; SyncSelection(); _ = SearchAsync(); },
                () => _personId == null && !_withPeople));
            Persons.Add(new FilterItem("Mit Personen", facets.WithPeople.ToString("N0"), () =>
            {
                _personId = null;
                _withPeople = true;
                SyncSelection();
                _ = SearchAsync();
            }, () => _withPeople));
        }
        foreach (var p in _personInfos)
        {
            int count = facets.Persons.GetValueOrDefault(p.Id);
            if (count == 0 && _personId != p.Id) continue;
            var (id, name) = (p.Id, p.Name);
            Persons.Add(new FilterItem(name, count.ToString("N0"), () =>
            {
                _personId2 = null;
                _personId = id;
                _personName = name;
                _withPeople = false;
                SyncSelection();
                _ = SearchAsync();
            }, () => _personId == id && _personId2 == null));
        }

        Albums.Clear();
        if (_albumInfos.Count > 0) Albums.Add(new AlbumItem(null, "", 0, this));
        foreach (var a in _albumInfos)
        {
            int count = facets.Albums.GetValueOrDefault(a.Id);
            // empty albums stay, so pictures can be dragged into a new album
            if (count == 0 && a.Pictures > 0 && _albumId != a.Id) continue;
            Albums.Add(new AlbumItem(a.Id, a.Name, count, this));
        }

        _selectedYear = _selectedPlace = _selectedPerson = null;
        _selectedAlbum = null;
        SyncSelection();
    }

    // ---- searching ------------------------------------------------------------------------

    public async Task SearchAsync()
    {
        var db = DatabasePath;
        if (!File.Exists(db))
        {
            ResultText = "Noch kein Index. Zuerst \"Fotos analysieren\".";
            return;
        }

        UpdateOrder();
        var facets = UpdateFacetsAsync();
        var root = _main.DestinationRoot;
        var query = CurrentQuery(ResultLimit);
        try
        {
            var (hits, total) = await Task.Run(() => new PhotoIndex(db).Search(query));
            Selected = null;
            Results.Clear();
            foreach (var h in hits) Results.Add(new PhotoHitViewModel(root, h, this));
            TileRows = [];
            RebuildRows();
            ResultText = total == 0 && QualityFilterHasNoRatings ? "Noch keine Bilder bewertet. Zuerst oben \"Bilder bewerten\"."
                : total == 0 ? $"Keine Treffer {ScopeText}."
                : total > hits.Count ? $"{total:N0} Treffer {ScopeText}, die {(query.Content != null ? "passendsten" : query.BestFirst ? "besten" : query.OldestFirst ? "ältesten" : "neuesten")} {hits.Count:N0} werden angezeigt."
                : $"{total:N0} Treffer {ScopeText}" + (query.Content != null ? ", passendste zuerst" : "");
            Selected = Results.FirstOrDefault();
        }
        catch (Exception ex)
        {
            ResultText = $"Suche fehlgeschlagen: {ex.Message}";
        }
        await facets;
    }
}
