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

    /// <summary>The rating for the preview, e.g. "Bewertung 5,8 von 10 · unscharf"; empty if not rated yet.</summary>
    public string QualityText => Hit.Aesthetic is { } a
        ? $"Bewertung {a.ToString("0.0", CultureInfo.CurrentCulture)} von 10"
          + (Hit.Sharpness < Logic.Recognition.Quality.PictureQuality.BlurThreshold ? "  ·  unscharf" : "")
        : "";

    public string CoordinatesText => Hit.Latitude is { } lat && Hit.Longitude is { } lon
        ? string.Create(CultureInfo.InvariantCulture, $"{lat:0.00000}, {lon:0.00000}")
        : "";

    private Logic.Recognition.PictureDetails? _details = hit.Details;
    /// <summary>Resolution, camera and exposure: stored by the analysis, or read from the file for the preview
    /// if the picture was analysed before details were stored.</summary>
    public Logic.Recognition.PictureDetails? Details
    {
        get => _details;
        internal set
        {
            if (!Set(ref _details, value)) return;
            OnPropertyChanged(nameof(DetailsText));
            OnPropertyChanged(nameof(ExifText));
            OnPropertyChanged(nameof(HasExif));
        }
    }

    /// <summary>"3000 × 4000 (12,0 MP) · 3,6 MB", then camera and lens, then exposure; one per line.</summary>
    public string DetailsText
    {
        get
        {
            if (Details is not { } d) return "";
            var first = new List<string>();
            if (d.ResolutionText is { } res) first.Add(res);
            if (d.Duration is { } length) first.Add(length.TotalHours >= 1 ? length.ToString(@"h\:mm\:ss") : length.ToString(@"m\:ss"));
            first.Add(Logic.Import.PhoneImporter.FormatBytes(d.FileSize));
            var lines = new List<string> { string.Join("  ·  ", first) };
            var camera = string.Join("  ·  ", new[] { d.Camera, d.Lens }.Where(s => s != null));
            if (camera.Length > 0) lines.Add(camera);
            if (d.Exposure != null) lines.Add(d.Exposure);
            if (d.OrientationText != null) lines.Add(d.OrientationText);
            return string.Join("\n", lines);
        }
    }

    /// <summary>All EXIF and GPS tags, one per line.</summary>
    public string ExifText => Details == null ? "" : string.Join("\n", Details.ExifLines());
    public bool HasExif => Details?.Exif != null;
}

/// <summary>One row of the tile view: the list of rows is virtualized, so only rows on screen exist.</summary>
public sealed class TileRow(IReadOnlyList<PhotoHitViewModel> items)
{
    public IReadOnlyList<PhotoHitViewModel> Items { get; } = items;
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
        AnalyzeCommand = new RelayCommand(() => _running = AnalyzeAllAsync(),
            () => !IsBusy && _main.People?.IsBusy != true && (AnalyzeTimeAndPlace || RatingChosen || SimilarityChosen || FacesChosen));
        RereadAllCommand = new RelayCommand(RereadAll,
            () => !IsBusy && _main.People?.IsBusy != true && AnalyzeTimeAndPlace);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        DownloadGeoCommand = new RelayCommand(() => _running = DownloadGeoAsync(), () => !IsBusy && !IsGeoAvailable);
        SearchCommand = new RelayCommand(() => _ = SearchAsync());
        Thumbnails = new ThumbnailLoader(dispatcher);
        _tileSize = Math.Clamp(_main.Viewer.TileSize, MinTileSize, MaxTileSize);
        UpdateDecodeSize();
        OpenFileCommand = new RelayCommand(() => Shell(Selected?.FullPath), () => Selected != null);
        SelectHitCommand = new RelayCommand<PhotoHitViewModel>(h => { if (h != null) Selected = h; });
        ShowInExplorerCommand = new RelayCommand(() => Explorer($"/select,\"{Selected?.FullPath}\""), () => Selected != null);
        OpenMapCommand = new RelayCommand(OpenMap, () => Selected?.HasLocation == true);
        InitAlbums();
        InitFilters();
        InitQuality();
        InitContent();
    }

    /// <summary>Time and place and/or rating, as chosen with the two check boxes, in one pass.</summary>
    public ICommand AnalyzeCommand { get; }
    /// <summary>Like <see cref="AnalyzeCommand"/>, but reads every file again, not only new and changed ones;
    /// faces, names, albums and ratings are kept.</summary>
    public ICommand RereadAllCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand DownloadGeoCommand { get; }
    public ICommand SearchCommand { get; }
    public ICommand OpenFileCommand { get; }
    public ICommand ShowInExplorerCommand { get; }
    public ICommand OpenMapCommand { get; }
    public ICommand SelectHitCommand { get; }

    internal ThumbnailLoader Thumbnails { get; }

    public ObservableCollection<PhotoHitViewModel> Results { get; } = new();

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

    /// <summary>0 newest first, 1 oldest first, 2 best rated first.</summary>
    public int SortIndex
    {
        get => _main.Viewer.BestFirst ? 2 : _main.Viewer.OldestFirst ? 1 : 0;
        set
        {
            if (value == SortIndex) return;
            _main.Viewer.BestFirst = value == 2;
            _main.Viewer.OldestFirst = value == 1;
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
        UpdateQualityStatus();
        if (IsGeoAvailable) _ = GetGeocoderAsync();
        if (!File.Exists(DatabasePath))
        {
            Results.Clear(); Years.Clear(); Places.Clear(); Persons.Clear(); Albums.Clear(); FillAlbums([]);
            Stats = "";
            ResultText = "";
            return;
        }
        await RefreshListsAsync();
        await SearchAsync();
        _ = UpdateOnThisDayAsync();
        _ = RefreshSavedSearchesAsync();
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

    // ---- analysing ------------------------------------------------------------------------

    /// <summary>Brings the index up to date. Called by the button and automatically after a sync copied pictures.</summary>
    public void StartIndex(bool automatic) => _ = RunIndexAsync(automatic);

    /// <summary>Like <see cref="StartIndex"/>, for callers that wait for the analysis to finish.</summary>
    public Task RunIndexAsync(bool automatic)
    {
        if (IsBusy) return Task.CompletedTask;
        if (automatic && !File.Exists(DatabasePath)) return Task.CompletedTask; // the first, long run is started by the user
        return _running = AnalyzeAsync(timeAndPlace: true, rating: false, rereadAll: false, automatic);
    }

    /// <summary>Stops a running analysis (used by the Personen tab, which runs it before the face scan).</summary>
    public void Cancel() => _cts?.Cancel();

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
        if (hit?.Details == null && hit != null) _ = LoadDetailsAsync(hit);
        _ = LoadPreviewPersonsAsync(hit, version);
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

    private string _previewPersons = "";
    /// <summary>"Personen: Anna (7 J.), Ben" for the picture in the preview.</summary>
    public string PreviewPersons { get => _previewPersons; private set => Set(ref _previewPersons, value); }

    private async Task LoadPreviewPersonsAsync(PhotoHitViewModel? hit, int version)
    {
        PreviewPersons = "";
        if (hit == null || !File.Exists(DatabasePath)) return;
        var db = DatabasePath;
        try
        {
            var persons = await Task.Run(() => new PhotoIndex(db).PersonsOn(hit.RelativePath));
            if (version != _previewVersion || persons.Count == 0) return;
            PreviewPersons = "Personen: " + string.Join(", ", persons.Select(p =>
                p.Birthday is { } b && PhotoIndex.AgeOn(b, hit.Hit.Taken) is { } age && hit.Hit.Source != DateSource.FileDate
                    ? $"{p.Name} ({age} J.)" : p.Name));
        }
        catch (Exception)
        {
            // the preview works without
        }
    }

    /// <summary>For a picture analysed before details were stored: read them from the file (the next analysis stores them).</summary>
    private static async Task LoadDetailsAsync(PhotoHitViewModel hit)
    {
        try
        {
            hit.Details = await Task.Run(() => Logic.Recognition.PictureDetails.Read(hit.FullPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // gone or locked: the preview shows its own note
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
