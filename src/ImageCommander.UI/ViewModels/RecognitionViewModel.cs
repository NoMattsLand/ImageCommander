using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ImageCommander.Logic.Infrastructure;
using ImageCommander.Logic.Recognition;

namespace ImageCommander.UI.ViewModels;

public sealed class PhotoHitViewModel(string root, PhotoHit hit, RecognitionViewModel owner) : ObservableObject
{
    public PhotoHit Hit { get; } = hit;
    public string FullPath { get; } = Path.Combine(root, hit.RelativePath);
    public string RelativePath => Hit.RelativePath;
    public string FileName => Path.GetFileName(Hit.RelativePath);
    public bool IsVideo { get; } = RecognitionViewModel.IsVideoFile(hit.RelativePath);

    /// <summary>Picture for the tiles, in the tiles' size. Asked for only while the tile is on screen
    /// (the list is virtualized), then loaded in the background.</summary>
    public ImageSource? Thumbnail => IsVideo ? null
        : owner.Thumbnails.Get(FullPath, owner.TileDecodeSize, () => OnPropertyChanged(nameof(Thumbnail)));

    /// <summary>Small picture for the list with pictures.</summary>
    public ImageSource? SmallThumbnail => IsVideo ? null
        : owner.Thumbnails.Get(FullPath, 96, () => OnPropertyChanged(nameof(SmallThumbnail)));

    internal void TileSizeChanged() => OnPropertyChanged(nameof(Thumbnail));

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    public string TakenText => Hit.Source == DateSource.FileName && Hit.Taken.TimeOfDay == TimeSpan.Zero
        ? Hit.Taken.ToString("dd.MM.yyyy", CultureInfo.CurrentCulture)
        : Hit.Taken.ToString("dd.MM.yyyy HH:mm", CultureInfo.CurrentCulture);

    public string SourceText => Hit.Source switch
    {
        DateSource.Exif => "Kamera",
        DateSource.FileName => "Dateiname",
        _ => "Dateidatum",
    };

    public string PlaceText
    {
        get
        {
            if (Hit.Place == null) return Hit.Latitude != null ? "(nur GPS)" : "";
            var parts = new List<string> { Hit.Place };
            if (Hit.City != null) parts.Add(Hit.City);
            if (Hit.Region != null && Hit.Region != Hit.Place && Hit.Region != Hit.City) parts.Add(Hit.Region);
            return string.Join(", ", parts);
        }
    }

    public string Country => Hit.Country ?? "";

    public bool HasLocation => Hit.Latitude != null;

    public string CoordinatesText => Hit.Latitude is { } lat && Hit.Longitude is { } lon
        ? string.Create(CultureInfo.InvariantCulture, $"{lat:0.00000}, {lon:0.00000}")
        : "";
}

/// <summary>One row of the tile view: the list of rows is virtualized, so only rows on screen exist.</summary>
public sealed class TileRow(IReadOnlyList<PhotoHitViewModel> items)
{
    public IReadOnlyList<PhotoHitViewModel> Items { get; } = items;
}

/// <summary>An entry of the year or place list. Selecting it applies the filter; it is shown selected
/// exactly while its filter is the active one.</summary>
public sealed class FilterItem(string label, string count, Action apply, Func<bool> isActive)
{
    public string Label { get; } = label;
    public string Count { get; } = count;
    public ICommand ApplyCommand { get; } = new RelayCommand(apply);
    public bool IsActive => isActive();
}

public sealed partial class RecognitionViewModel : ObservableObject
{
    private const int ResultLimit = 5000;

    private readonly MainViewModel _main;
    private readonly Dispatcher _dispatcher;
    private readonly string _geoDirectory = Path.Combine(AppPaths.DataDirectory, "geonames");
    private Task<GeoNamesGeocoder?>? _geocoder;
    private CancellationTokenSource? _cts;
    private Task? _running;
    private int _previewVersion;

    public RecognitionViewModel(MainViewModel main, Dispatcher dispatcher)
    {
        _main = main;
        _dispatcher = dispatcher;
        IndexCommand = new RelayCommand(() => StartIndex(automatic: false), () => !IsBusy && _main.People?.IsBusy != true);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        DownloadGeoCommand = new RelayCommand(() => _running = DownloadGeoAsync(), () => !IsBusy && !IsGeoAvailable);
        SearchCommand = new RelayCommand(() => _ = SearchAsync());
        ResetCommand = new RelayCommand(() =>
        {
            _placeText = ""; _from = null; _to = null; _onlyWithLocation = false; _personId = null; _albumId = null;
            OnPropertyChanged(nameof(PlaceText)); OnPropertyChanged(nameof(From)); OnPropertyChanged(nameof(To)); OnPropertyChanged(nameof(OnlyWithLocation));
            SyncSelection();
            _ = SearchAsync();
        });
        Thumbnails = new ThumbnailLoader(dispatcher);
        _tileSize = Math.Clamp(_main.Viewer.TileSize, MinTileSize, MaxTileSize);
        UpdateDecodeSize();
        OpenFileCommand = new RelayCommand(() => Shell(Selected?.FullPath), () => Selected != null);
        SelectHitCommand = new RelayCommand<PhotoHitViewModel>(h => { if (h != null) Selected = h; });
        ShowInExplorerCommand = new RelayCommand(() => Explorer($"/select,\"{Selected?.FullPath}\""), () => Selected != null);
        OpenMapCommand = new RelayCommand(OpenMap, () => Selected?.HasLocation == true);
        InitAlbums();
    }

    public ICommand IndexCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand DownloadGeoCommand { get; }
    public ICommand SearchCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand OpenFileCommand { get; }
    public ICommand ShowInExplorerCommand { get; }
    public ICommand OpenMapCommand { get; }
    public ICommand SelectHitCommand { get; }

    internal ThumbnailLoader Thumbnails { get; }

    public ObservableCollection<PhotoHitViewModel> Results { get; } = new();
    public ObservableCollection<FilterItem> Years { get; } = new();
    public ObservableCollection<FilterItem> Places { get; } = new();
    public ObservableCollection<FilterItem> Persons { get; } = new();

    internal string DatabasePath => Path.Combine(_main.DestinationRoot, PhotoIndex.FileName);

    // ---- state ----------------------------------------------------------------------------

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set { if (Set(ref _isBusy, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    private bool _isGeoAvailable;
    public bool IsGeoAvailable
    {
        get => _isGeoAvailable;
        private set { if (Set(ref _isGeoAvailable, value)) { OnPropertyChanged(nameof(IsGeoMissing)); CommandManager.InvalidateRequerySuggested(); } }
    }

    public bool IsGeoMissing => !IsGeoAvailable;

    private string _geoStatus = "";
    public string GeoStatus { get => _geoStatus; private set => Set(ref _geoStatus, value); }

    private double _progress;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }

    private string _progressText = "";
    public string ProgressText { get => _progressText; private set => Set(ref _progressText, value); }

    private string _status = "Noch nicht analysiert. \"Fotos analysieren\" liest Aufnahmezeit und GPS-Position aller Bilder.";
    public string Status { get => _status; private set => Set(ref _status, value); }

    private string _stats = "";
    public string Stats { get => _stats; private set => Set(ref _stats, value); }

    // ---- search ---------------------------------------------------------------------------

    private string _placeText = "";
    public string PlaceText { get => _placeText; set { if (Set(ref _placeText, value)) SyncSelection(); } }

    private DateTime? _from;
    public DateTime? From { get => _from; set { if (Set(ref _from, value)) SyncSelection(); } }

    private DateTime? _to;
    public DateTime? To { get => _to; set { if (Set(ref _to, value)) SyncSelection(); } }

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

    private long? _personId;
    private string _personName = "";

    private FilterItem? _selectedPerson;
    /// <summary>Selected entry of the person list; selecting one shows only pictures with that person.</summary>
    public FilterItem? SelectedPerson
    {
        get => _selectedPerson;
        set
        {
            if (value != null && !value.IsActive) value.ApplyCommand.Execute(null);
            SyncSelection();
        }
    }

    /// <summary>Shows all pictures of a person (from the Personen tab).</summary>
    public void ShowPerson(long personId, string name)
    {
        _placeText = ""; _from = null; _to = null;
        OnPropertyChanged(nameof(PlaceText)); OnPropertyChanged(nameof(From)); OnPropertyChanged(nameof(To));
        _personId = personId;
        _personName = name;
        _albumId = null;
        SyncSelection();
        _ = SearchAsync();
    }

    private FilterItem? _selectedPlace;
    /// <summary>Selected entry of the place list; selecting one puts the place into the search field.</summary>
    public FilterItem? SelectedPlace
    {
        get => _selectedPlace;
        set
        {
            if (value != null && !value.IsActive) value.ApplyCommand.Execute(null);
            SyncSelection();
        }
    }

    /// <summary>Marks the list entries that match the current filter (none if the dates or the text were
    /// typed by hand and match no entry).</summary>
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

    private bool _onlyWithLocation;
    public bool OnlyWithLocation { get => _onlyWithLocation; set { if (Set(ref _onlyWithLocation, value)) _ = SearchAsync(); } }

    private string _resultText = "";
    public string ResultText { get => _resultText; private set => Set(ref _resultText, value); }

    private PhotoHitViewModel? _selected;
    private PhotoHitViewModel? _anchor; // start of a Shift-click range
    /// <summary>The picture in the preview. Setting it marks only this picture; Ctrl/Shift-clicks
    /// (<see cref="ClickHit"/>) mark several, which then go together into an album or a drag.</summary>
    public PhotoHitViewModel? Selected
    {
        get => _selected;
        set { _anchor = value; Select(value, keepMarks: false); }
    }

    private void Select(PhotoHitViewModel? value, bool keepMarks)
    {
        if (!keepMarks)
            foreach (var h in Results)
                if (h.IsSelected && !ReferenceEquals(h, value)) h.IsSelected = false;
        if (value != null) value.IsSelected = true;
        if (ReferenceEquals(_selected, value))
        {
            OnPropertyChanged(nameof(Selected)); // the marks may have changed: the window updates the list views
            return;
        }
        _selected = value;
        OnPropertyChanged(nameof(Selected));
        CommandManager.InvalidateRequerySuggested();
        _ = LoadPreviewAsync(ShowPreview ? value : null);
    }

    /// <summary>A click on a picture: alone selects it, Ctrl adds or removes it, Shift marks the range from the last click.</summary>
    public void ClickHit(PhotoHitViewModel hit, ModifierKeys modifiers)
    {
        if (modifiers.HasFlag(ModifierKeys.Shift) && _anchor != null && Results.IndexOf(_anchor) is >= 0 and var from)
        {
            int to = Results.IndexOf(hit);
            if (to < 0) return;
            if (!modifiers.HasFlag(ModifierKeys.Control))
                foreach (var h in Results) h.IsSelected = false;
            for (int i = Math.Min(from, to); i <= Math.Max(from, to); i++) Results[i].IsSelected = true;
            Select(hit, keepMarks: true);
        }
        else if (modifiers.HasFlag(ModifierKeys.Control))
        {
            _anchor = hit;
            if (hit.IsSelected && Results.Any(h => h.IsSelected && !ReferenceEquals(h, hit)))
            {
                hit.IsSelected = false;
                Select(ReferenceEquals(_selected, hit) ? Results.LastOrDefault(h => h.IsSelected) : _selected, keepMarks: true);
            }
            else Select(hit, keepMarks: true);
        }
        else Selected = hit;
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Marks exactly these pictures (the selection of a list view); <paramref name="primary"/> is previewed.</summary>
    public void SetMarked(IReadOnlyCollection<PhotoHitViewModel> marked, PhotoHitViewModel? primary)
    {
        var set = marked.ToHashSet();
        foreach (var h in Results) h.IsSelected = set.Contains(h);
        if (primary != null && !set.Contains(primary)) primary = null;
        _anchor = primary ?? marked.LastOrDefault();
        Select(primary ?? marked.LastOrDefault(), keepMarks: true);
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>The marked pictures, in list order; the selected one if none is marked.</summary>
    public List<PhotoHitViewModel> MarkedHits()
    {
        var list = Results.Where(h => h.IsSelected).ToList();
        if (list.Count == 0 && Selected != null) list.Add(Selected);
        return list;
    }

    public int MarkedCount => Results.Count(h => h.IsSelected);

    // ---- view options (saved in settings.json) ----------------------------------------------

    public const double MinTileSize = 80, MaxTileSize = 400;

    /// <summary>0 list, 1 list with pictures, 2 tiles.</summary>
    public int ViewModeIndex
    {
        get => _main.Viewer.Mode switch { "List" => 0, "ListWithPictures" => 1, _ => 2 };
        set
        {
            var mode = value switch { 0 => "List", 1 => "ListWithPictures", _ => "Tiles" };
            if (_main.Viewer.Mode == mode) return;
            _main.Viewer.Mode = mode;
            _main.SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsListMode));
            OnPropertyChanged(nameof(IsListWithPicturesMode));
            OnPropertyChanged(nameof(IsTileMode));
        }
    }

    public bool IsListMode => ViewModeIndex == 0;
    public bool IsListWithPicturesMode => ViewModeIndex == 1;
    public bool IsTileMode => ViewModeIndex == 2;

    private double _tileSize;
    /// <summary>Width of a tile in device-independent pixels.</summary>
    public double TileSize
    {
        get => _tileSize;
        set
        {
            value = Math.Round(Math.Clamp(value, MinTileSize, MaxTileSize));
            if (!Set(ref _tileSize, value)) return;
            _main.Viewer.TileSize = value;
            _main.SaveSettings();
            OnPropertyChanged(nameof(TileHeight));
            UpdateDecodeSize();
            RebuildRows();
        }
    }

    /// <summary>Height of a tile including the date below it.</summary>
    public double TileHeight => TileSize + (ShowCaptions ? 20 : 0);

    public bool ShowCaptions
    {
        get => _main.Viewer.ShowCaptions;
        set
        {
            if (_main.Viewer.ShowCaptions == value) return;
            _main.Viewer.ShowCaptions = value;
            _main.SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(TileHeight));
        }
    }

    /// <summary>The big preview on the right; off leaves more room for the tiles and loads nothing big.</summary>
    public bool ShowPreview
    {
        get => _main.Viewer.ShowPreview;
        set
        {
            if (_main.Viewer.ShowPreview == value) return;
            _main.Viewer.ShowPreview = value;
            _main.SaveSettings();
            OnPropertyChanged();
            _ = LoadPreviewAsync(value ? Selected : null);
        }
    }

    /// <summary>0 newest first, 1 oldest first.</summary>
    public int SortIndex
    {
        get => _main.Viewer.OldestFirst ? 1 : 0;
        set
        {
            bool oldest = value == 1;
            if (_main.Viewer.OldestFirst == oldest) return;
            _main.Viewer.OldestFirst = oldest;
            _main.SaveSettings();
            OnPropertyChanged();
            _ = SearchAsync();
        }
    }

    private double _dpiScale = 1;
    /// <summary>Screen scaling (1.5 at 150 %), so thumbnails are decoded sharp enough.</summary>
    public double DpiScale
    {
        get => _dpiScale;
        set { if (Set(ref _dpiScale, value)) UpdateDecodeSize(); }
    }

    private int _tileDecodeSize = 192;
    internal int TileDecodeSize => _tileDecodeSize;

    private void UpdateDecodeSize()
    {
        int size = ThumbnailLoader.Bucket(TileSize * DpiScale);
        if (size == _tileDecodeSize) return;
        _tileDecodeSize = size;
        foreach (var hit in Results) hit.TileSizeChanged();
    }

    private double _tileAreaWidth;
    /// <summary>Width the tile list has (set by the window); decides how many tiles fit in a row.</summary>
    public double TileAreaWidth
    {
        get => _tileAreaWidth;
        set { if (Math.Abs(_tileAreaWidth - value) > 0.5) { _tileAreaWidth = value; RebuildRows(); } }
    }

    public int Columns { get; private set; } = 1;

    private IReadOnlyList<TileRow> _tileRows = [];
    public IReadOnlyList<TileRow> TileRows { get => _tileRows; private set => Set(ref _tileRows, value); }

    private const double TileMargin = 8; // 4 on each side

    private void RebuildRows()
    {
        int columns = Math.Max(1, (int)((TileAreaWidth - SystemParameters.VerticalScrollBarWidth - 4) / (TileSize + TileMargin)));
        if (columns == Columns && TileRows.Sum(r => r.Items.Count) == Results.Count && TileRows.Count > 0) return;
        Columns = columns;
        var rows = new List<TileRow>((Results.Count + columns - 1) / columns);
        for (int i = 0; i < Results.Count; i += columns)
            rows.Add(new TileRow(Results.Skip(i).Take(columns).ToList()));
        TileRows = rows;
    }

    /// <summary>Row of the tile view that shows the hit, to scroll it into view.</summary>
    public TileRow? RowOf(PhotoHitViewModel? hit)
    {
        if (hit == null) return null;
        int index = Results.IndexOf(hit);
        return index < 0 || Columns == 0 || index / Columns >= TileRows.Count ? null : TileRows[index / Columns];
    }

    /// <summary>Arrow keys in the tile view: steps of one tile or one row.</summary>
    public void MoveSelection(int step)
    {
        if (Results.Count == 0) return;
        int index = Selected == null ? 0 : Results.IndexOf(Selected) + step;
        Selected = Results[Math.Clamp(index, 0, Results.Count - 1)];
    }

    public void SelectEdge(bool last)
    {
        if (Results.Count > 0) Selected = last ? Results[^1] : Results[0];
    }

    private ImageSource? _preview;
    public ImageSource? Preview { get => _preview; private set => Set(ref _preview, value); }

    private string? _videoPath;
    /// <summary>File the embedded VLC player shows; null while a picture is selected.</summary>
    public string? VideoPath { get => _videoPath; private set => Set(ref _videoPath, value); }

    private bool _isVideo;
    public bool IsVideo { get => _isVideo; private set { if (Set(ref _isVideo, value)) OnPropertyChanged(nameof(IsPicture)); } }

    public bool IsPicture => !IsVideo;

    private string _previewNote = "";
    public string PreviewNote { get => _previewNote; private set => Set(ref _previewNote, value); }

    // ---- loading --------------------------------------------------------------------------

    /// <summary>Shows what is already in the database, without analysing anything.</summary>
    public async Task LoadAsync()
    {
        UpdateGeoStatus(null);
        if (IsGeoAvailable) _ = GetGeocoderAsync();
        if (!File.Exists(DatabasePath))
        {
            Results.Clear(); Years.Clear(); Places.Clear(); Persons.Clear(); FillAlbums([]);
            Stats = "";
            ResultText = "";
            return;
        }
        await RefreshListsAsync();
        await SearchAsync();
        if (!_albumsCheckedOnStart && AutoSyncAlbums)
        {
            _albumsCheckedOnStart = true; // pictures may have been turned or replaced since the last run
            _ = SyncAllAlbumsAsync();
        }
    }

    private void UpdateGeoStatus(GeoNamesGeocoder? geo)
    {
        IsGeoAvailable = GeoNamesGeocoder.IsAvailable(_geoDirectory);
        GeoStatus = !IsGeoAvailable
            ? "Ortsdaten fehlen: Ohne sie werden GPS-Positionen gespeichert, aber noch keinem Ort zugeordnet."
            : geo != null
                ? $"Ortsdaten: {geo.Count:N0} Orte weltweit, offline. {GeoNamesGeocoder.Attribution}"
                : $"Ortsdaten vorhanden. {GeoNamesGeocoder.Attribution}";
    }

    private Task<GeoNamesGeocoder?> GetGeocoderAsync()
    {
        if (_geocoder == null || (_geocoder.IsCompleted && _geocoder.Result == null && GeoNamesGeocoder.IsAvailable(_geoDirectory)))
        {
            var dir = _geoDirectory;
            _geocoder = Task.Run(() => GeoNamesGeocoder.TryLoad(dir));
            _geocoder.ContinueWith(t => { if (t.IsCompletedSuccessfully) UpdateGeoStatus(t.Result); },
                TaskScheduler.FromCurrentSynchronizationContext());
        }
        return _geocoder;
    }

    /// <summary>Reloads the year, place and person lists, e.g. after people were named.</summary>
    public Task RefreshAsync() => RefreshListsAsync();

    private async Task RefreshListsAsync()
    {
        var db = DatabasePath;
        if (!File.Exists(db)) return;
        try
        {
            var (stats, years, places, persons, albums) = await Task.Run(() =>
            {
                var index = new PhotoIndex(db);
                return (index.Stats(), index.Years(), index.Places(300), index.Persons(), index.Albums());
            });

            Stats = $"{stats.Photos:N0} Bilder im Index  ·  {stats.WithLocation:N0} mit GPS ({stats.WithPlace:N0} mit Ort)  ·  " +
                    $"Zeit aus Kamera {stats.FromExif:N0}, Dateiname {stats.FromFileName:N0}, Dateidatum {stats.FromFileDate:N0}";

            Years.Clear();
            Years.Add(new FilterItem("Alle Jahre", years.Sum(y => y.Count).ToString("N0"), ClearDates, () => From == null && To == null));
            foreach (var y in years)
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
            foreach (var p in places)
            {
                var name = p.Place;
                Places.Add(new FilterItem(p.Country != null ? $"{p.Place}, {p.Country}" : p.Place, p.Count.ToString("N0"), () =>
                {
                    PlaceText = name;
                    _ = SearchAsync();
                }, () => string.Equals(PlaceText.Trim(), name, StringComparison.OrdinalIgnoreCase)));
            }

            Persons.Clear();
            if (persons.Count > 0)
                Persons.Add(new FilterItem("Alle Personen", "", () => { _personId = null; SyncSelection(); _ = SearchAsync(); }, () => _personId == null));
            foreach (var p in persons.Where(p => p.Photos > 0))
            {
                var (id, name) = (p.Id, p.Name);
                Persons.Add(new FilterItem(name, p.Photos.ToString("N0"), () =>
                {
                    _personId = id;
                    _personName = name;
                    SyncSelection();
                    _ = SearchAsync();
                }, () => _personId == id));
            }
            if (_personId is { } current && persons.FirstOrDefault(p => p.Id == current) is { } still) _personName = still.Name;
            else _personId = null; // deleted or merged

            FillAlbums(albums);

            _selectedYear = _selectedPlace = _selectedPerson = null;
            _selectedAlbum = null;
            SyncSelection();
        }
        catch (Exception ex)
        {
            Stats = $"Index kann nicht gelesen werden: {ex.Message}";
        }
    }

    /// <summary>Removes the date filter: search in all years.</summary>
    private void ClearDates()
    {
        From = null;
        To = null;
        _ = SearchAsync();
    }

    private string ScopeText => (_albumId != null ? $"im Album „{_albumName}“ " : "")
        + (_personId != null ? $"mit {_personName} " : "") + DateScopeText;

    private string DateScopeText => (From, To) switch
    {
        (null, null) => "in allen Jahren",
        ({ } f, { } t) when f.Month == 1 && f.Day == 1 && t.Year == f.Year && t.Month == 12 && t.Day == 31 => $"im Jahr {f.Year}",
        ({ } f, { } t) => $"vom {f:dd.MM.yyyy} bis {t:dd.MM.yyyy}",
        ({ } f, null) => $"ab {f:dd.MM.yyyy}",
        (null, { } t) => $"bis {t:dd.MM.yyyy}",
    };

    public async Task SearchAsync()
    {
        var db = DatabasePath;
        if (!File.Exists(db))
        {
            ResultText = "Noch kein Index. Zuerst \"Fotos analysieren\".";
            return;
        }

        var root = _main.DestinationRoot;
        var query = new PhotoQuery(PlaceText, From, To, OnlyWithLocation, ResultLimit, _personId, _main.Viewer.OldestFirst, _albumId);
        try
        {
            var (hits, total) = await Task.Run(() => new PhotoIndex(db).Search(query));
            Selected = null;
            Results.Clear();
            foreach (var h in hits) Results.Add(new PhotoHitViewModel(root, h, this));
            TileRows = [];
            RebuildRows();
            ResultText = total == 0 ? $"Keine Treffer {ScopeText}."
                : total > hits.Count ? $"{total:N0} Treffer {ScopeText}, die {(query.OldestFirst ? "ältesten" : "neuesten")} {hits.Count:N0} werden angezeigt."
                : $"{total:N0} Treffer {ScopeText}";
            Selected = Results.FirstOrDefault();
        }
        catch (Exception ex)
        {
            ResultText = $"Suche fehlgeschlagen: {ex.Message}";
        }
    }

    // ---- analysing ------------------------------------------------------------------------

    /// <summary>Brings the index up to date. Called by the button and automatically after a sync copied pictures.</summary>
    public void StartIndex(bool automatic) => _ = RunIndexAsync(automatic);

    /// <summary>Like <see cref="StartIndex"/>, for callers that wait for the analysis to finish.</summary>
    public Task RunIndexAsync(bool automatic)
    {
        if (IsBusy) return Task.CompletedTask;
        if (automatic && !File.Exists(DatabasePath)) return Task.CompletedTask; // the first, long run is started by the user
        return _running = IndexAsync(automatic);
    }

    /// <summary>Stops a running analysis (used by the Personen tab, which runs it before the face scan).</summary>
    public void Cancel() => _cts?.Cancel();

    private async Task IndexAsync(bool automatic)
    {
        var root = _main.DestinationRoot;
        var db = DatabasePath;
        var includeVideos = _main.IncludeVideos;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        Progress = 0;
        Status = "Suche Dateien…";
        _main.Log($"Bilder: Analyse gestartet{(automatic ? " (nach Synch)" : "")}.");

        try
        {
            var geocoder = await GetGeocoderAsync();
            var result = await Task.Run(() => PhotoIndexer.Run(
                new PhotoIndex(db), root, includeVideos, geocoder,
                progress: p => _dispatcher.BeginInvoke(() => ShowProgress(p)),
                log: m => _main.Log($"Bilder: {m}"),
                ct: cts.Token));

            var counts = $"{result.Files:N0} Dateien, {result.Read:N0} neu gelesen, {result.Unchanged:N0} unverändert"
                + (result.PlacesAssigned > 0 ? $", {result.PlacesAssigned:N0} Orte zugeordnet" : "")
                + (result.Removed > 0 ? $", {result.Removed:N0} entfernt" : "")
                + (result.Failed > 0 ? $", {result.Failed:N0} nicht lesbar" : "");
            Status = result.Completed ? $"Fertig. {counts}." : $"{result.Error}. {counts}. Bereits Gelesenes ist gespeichert.";
            _main.Log($"Bilder: {Status}");
        }
        catch (Exception ex)
        {
            Status = $"Fehler: {ex.Message}";
            _main.Log($"Bilder: {Status}");
        }
        finally
        {
            IsBusy = false;
            ProgressText = "";
            _cts = null;
        }

        await RefreshListsAsync();
        await SearchAsync();
    }

    private void ShowProgress(IndexProgress p)
    {
        if (!IsBusy) return;
        Progress = p.FilesTotal > 0 ? 100.0 * p.FilesDone / p.FilesTotal : 0;
        ProgressText = $"{p.FilesDone:N0} von {p.FilesTotal:N0} Dateien  ·  {p.Read:N0} gelesen  ·  {p.Unchanged:N0} unverändert";
        Status = p.CurrentFile is { } f ? $"Lese {f}" : "Prüfe…";
    }

    private async Task DownloadGeoAsync()
    {
        if (IsBusy) return;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        _main.Log($"Bilder: Lade Ortsdaten von {GeoNamesGeocoder.CitiesUrl}");
        try
        {
            await GeoNamesGeocoder.DownloadAsync(_geoDirectory,
                s => _dispatcher.BeginInvoke(() => Status = s), cts.Token);
            _geocoder = null;
            Status = "Ortsdaten geladen. Ordne GPS-Positionen Orten zu…";
            var geo = await GetGeocoderAsync();
            if (geo != null && File.Exists(DatabasePath))
            {
                var db = DatabasePath;
                var assigned = await Task.Run(() => PhotoIndexer.AssignPlaces(new PhotoIndex(db), geo, cts.Token));
                Status = $"Ortsdaten geladen. {assigned:N0} Bildern wurde ein Ort zugeordnet.";
            }
            else
            {
                Status = "Ortsdaten geladen.";
            }
            _main.Log($"Bilder: {Status}");
        }
        catch (OperationCanceledException)
        {
            Status = "Download abgebrochen.";
        }
        catch (Exception ex)
        {
            Status = $"Ortsdaten konnten nicht geladen werden: {ex.Message}";
            _main.Log($"Bilder: {Status}");
        }
        finally
        {
            IsBusy = false;
            _cts = null;
            UpdateGeoStatus(_geocoder is { IsCompletedSuccessfully: true } t ? t.Result : null);
        }

        await RefreshListsAsync();
        await SearchAsync();
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_running is { } t) await Task.WhenAny(t, Task.Delay(TimeSpan.FromSeconds(10)));
    }

    // ---- preview and actions --------------------------------------------------------------

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".3gp", ".mov", ".mkv", ".webm" };

    internal static bool IsVideoFile(string path) => VideoExtensions.Contains(Path.GetExtension(path));

    private async Task LoadPreviewAsync(PhotoHitViewModel? hit)
    {
        var version = ++_previewVersion;
        Preview = null;
        PreviewNote = "";
        bool isVideo = hit != null && VideoExtensions.Contains(Path.GetExtension(hit.FullPath));
        VideoPath = isVideo ? hit!.FullPath : null; // the embedded player starts or stops on this
        IsVideo = isVideo;
        if (hit == null || isVideo) return;

        try
        {
            var image = await Task.Run(() => ThumbnailLoader.LoadUpright(hit.FullPath, 900));
            if (version == _previewVersion) Preview = image;
        }
        catch (Exception)
        {
            if (version == _previewVersion) PreviewNote = "Keine Vorschau möglich. Doppelklick zum Öffnen.";
        }
    }

    private void OpenMap()
    {
        if (Selected?.Hit is not { Latitude: { } lat, Longitude: { } lon }) return;
        Shell(string.Create(CultureInfo.InvariantCulture, $"https://www.openstreetmap.org/?mlat={lat:0.00000}&mlon={lon:0.00000}#map=15/{lat:0.00000}/{lon:0.00000}"));
    }

    private void Shell(string? target)
    {
        if (string.IsNullOrEmpty(target)) return;
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { _main.Log($"Kann {target} nicht öffnen: {ex.Message}"); }
    }

    private void Explorer(string args)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true }); } catch { }
    }
}
