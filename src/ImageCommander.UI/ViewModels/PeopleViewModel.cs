using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Infrastructure;
using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Faces;

namespace ImageCommander.UI.ViewModels;

/// <summary>An entry of the people or the group list on the left of the Personen tab.</summary>
/// <param name="faceCount">Faces to page through when it is shown.</param>
public sealed class PeopleEntry(bool isPerson, long id, string name, string count, string? note, ImageSource? thumbnail, int faceCount = 0)
{
    public int FaceCount { get; } = faceCount;
    public bool IsPerson { get; } = isPerson;
    public long Id { get; } = id;
    public string Name { get; } = name;
    public string Count { get; } = count;
    public string? Note { get; } = note;
    public bool HasNote => !string.IsNullOrEmpty(Note);
    public ImageSource? Thumbnail { get; } = thumbnail;
    /// <summary>"Unbekannt": unnamed faces in no group, to be named by hand.</summary>
    public bool IsUnknown => !IsPerson && Id == PeopleViewModel.UnknownId;
}

/// <param name="pickMode">Face of an unnamed group: starts selected; deselected faces are someone else.</param>
public sealed class FaceViewModel(FaceItem face, string root, bool ofPerson, bool pickMode = false) : ObservableObject
{
    public bool PickMode { get; } = pickMode;
    public long Id => Face.Id;
    public FaceItem Face { get; } = face;
    public ImageSource? Thumbnail { get; } = PeopleViewModel.ToImage(face.Thumbnail);
    /// <summary>Suggested for the shown person by similarity, not yet confirmed (faces of unnamed groups never are).</summary>
    public bool IsSuggestion { get; } = ofPerson && !face.Confirmed;
    /// <summary>Confirmed face of the shown person.</summary>
    public bool IsConfirmed { get; } = ofPerson && face.Confirmed;
    public string? FullPath { get; } = face.RelativePath is { } p ? Path.Combine(root, p) : null;
    public string ToolTip => $"{Face.Taken:dd.MM.yyyy}  ·  {Face.RelativePath}"
        + (IsSuggestion ? "\nVorschlag: noch nicht bestätigt" : IsConfirmed ? "\nBestätigt" : "")
        + (PickMode || IsSuggestion || IsConfirmed ? "\nRechtsklick: gehört nicht dazu (rotes X), erneut: doch" : "")
        + "\nAuf einen Namen links ziehen ordnet das Gesicht (oder alle markierten) dieser Person zu.";

    private bool _isPreview;
    /// <summary>Its picture is the one shown next to the faces.</summary>
    public bool IsPreview { get => _isPreview; set => Set(ref _isPreview, value); }

    private bool _isSelected = pickMode;
    public bool IsSelected
    {
        get => _isSelected;
        set { if (Set(ref _isSelected, value) && PickMode) OnPropertyChanged(nameof(IsRejected)); }
    }

    private bool _rejectedFromPerson;
    /// <summary>Marked with a red X: not this person (a face of a person), or someone else (a face of a group,
    /// where it is the same as deselected). Applied by Speichern or Benennen.</summary>
    public bool IsRejected
    {
        get => PickMode ? !IsSelected : _rejectedFromPerson;
        set
        {
            if (PickMode) IsSelected = !value;
            else Set(ref _rejectedFromPerson, value);
        }
    }
}

public sealed partial class PeopleViewModel : ObservableObject
{
    /// <summary>Faces per page.</summary>
    public const int PageSize = 600;
    internal const long UnknownId = -1;

    private readonly MainViewModel _main;
    private readonly Dispatcher _dispatcher;
    private readonly string _modelDirectory = Path.Combine(AppPaths.DataDirectory, "models");
    private FaceAnalyzer? _analyzer;
    private CancellationTokenSource? _cts;
    private Task? _running;
    private int _loadVersion;

    public PeopleViewModel(MainViewModel main, Dispatcher dispatcher)
    {
        _main = main;
        _dispatcher = dispatcher;
        DownloadModelsCommand = new RelayCommand(() => _running = DownloadModelsAsync(), () => !IsBusy && !IsModelAvailable);
        ScanCommand = new RelayCommand(() => StartScan(automatic: false), () => !IsBusy && IsModelAvailable && !_main.Recognition.IsBusy);
        CancelCommand = new RelayCommand(() => { _cts?.Cancel(); _main.Recognition.Cancel(); }, () => IsBusy);
        NameCommand = new RelayCommand(() => _ = NameAsync(),
            () => Current != null && !string.IsNullOrWhiteSpace(NameText) && (Current.IsPerson || HasSelection));
        IgnoreCommand = new RelayCommand(() => _ = IgnoreAsync(), () => Current != null && HasSelection);
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => Current?.IsPerson == true && !IsBusy
            && Faces.Any(f => f.IsRejected || f.IsSuggestion));
        DeletePersonCommand = new RelayCommand(DeletePerson, () => Current?.IsPerson == true);
        ShowPhotosCommand = new RelayCommand(ShowPhotos, () => Current?.IsPerson == true);
        OpenFaceCommand = new RelayCommand<FaceViewModel>(f => Open(f?.FullPath));
        OpenPreviewCommand = new RelayCommand(() => Open(PreviewFace?.FullPath), () => PreviewFace?.FullPath != null);
        ShowPreviewInExplorerCommand = new RelayCommand(() =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{PreviewFace?.FullPath}\"") { UseShellExecute = true }); } catch { }
        }, () => PreviewFace?.FullPath != null);
        PreviousPageCommand = new RelayCommand(() => { _page--; _ = LoadFacesAsync(); }, () => _page > 0);
        NextPageCommand = new RelayCommand(() => { _page++; _ = LoadFacesAsync(); }, () => (_page + 1) * PageSize < (Current?.FaceCount ?? 0));
    }

    private void Open(string? path)
    {
        if (path == null) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { _main.Log($"Kann {path} nicht öffnen: {ex.Message}"); }
    }

    public ICommand DownloadModelsCommand { get; }
    public ICommand ScanCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand NameCommand { get; }
    public ICommand IgnoreCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand DeletePersonCommand { get; }
    public ICommand ShowPhotosCommand { get; }
    public ICommand OpenFaceCommand { get; }
    public ICommand OpenPreviewCommand { get; }
    public ICommand ShowPreviewInExplorerCommand { get; }
    public ICommand PreviousPageCommand { get; }
    public ICommand NextPageCommand { get; }

    public ObservableCollection<PeopleEntry> Persons { get; } = new();
    public ObservableCollection<PeopleEntry> Groups { get; } = new();
    public ObservableCollection<FaceViewModel> Faces { get; } = new();
    public ObservableCollection<string> PersonNames { get; } = new();

    private string DatabasePath => Path.Combine(_main.DestinationRoot, PhotoIndex.FileName);

    // ---- state ----------------------------------------------------------------------------

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set { if (Set(ref _isBusy, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    private bool _isModelAvailable;
    public bool IsModelAvailable
    {
        get => _isModelAvailable;
        private set { if (Set(ref _isModelAvailable, value)) { OnPropertyChanged(nameof(IsModelMissing)); CommandManager.InvalidateRequerySuggested(); } }
    }

    public bool IsModelMissing => !IsModelAvailable;

    private string _modelStatus = "";
    public string ModelStatus { get => _modelStatus; private set => Set(ref _modelStatus, value); }

    private double _progress;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }

    private string _progressText = "";
    public string ProgressText { get => _progressText; private set => Set(ref _progressText, value); }

    private string _status = "Noch keine Gesichter gesucht.";
    public string Status { get => _status; private set => Set(ref _status, value); }

    private string _stats = "";
    public string Stats { get => _stats; private set => Set(ref _stats, value); }

    private PeopleEntry? _selectedPerson;
    public PeopleEntry? SelectedPerson
    {
        get => _selectedPerson;
        set
        {
            if (!Set(ref _selectedPerson, value) || value == null) return;
            if (_selectedGroup != null) { _selectedGroup = null; OnPropertyChanged(nameof(SelectedGroup)); }
            Current = value;
        }
    }

    private PeopleEntry? _selectedGroup;
    public PeopleEntry? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (!Set(ref _selectedGroup, value) || value == null) return;
            if (_selectedPerson != null) { _selectedPerson = null; OnPropertyChanged(nameof(SelectedPerson)); }
            Current = value;
        }
    }

    private PeopleEntry? _current;
    /// <summary>The person or group whose faces are shown.</summary>
    public PeopleEntry? Current
    {
        get => _current;
        private set
        {
            if (_current == null || value == null || _current.IsPerson != value.IsPerson || _current.Id != value.Id) _page = 0;
            _current = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasCurrent));
            OnPropertyChanged(nameof(HasNoCurrent));
            OnPropertyChanged(nameof(IsPersonShown));
            OnPropertyChanged(nameof(IsGroupShown));
            OnPropertyChanged(nameof(IsPickMode));
            OnPropertyChanged(nameof(HintText));
            NameText = value is { IsPerson: true } ? value.Name : "";
            CommandManager.InvalidateRequerySuggested();
            _ = LoadFacesAsync();
            _ = LoadProfileAsync();
        }
    }

    public bool HasCurrent => Current != null;
    public bool HasNoCurrent => Current == null;
    public bool IsPersonShown => Current?.IsPerson == true;
    public bool IsGroupShown => Current is { IsPerson: false };
    /// <summary>An unnamed group is shown: all faces start selected, a click deselects a wrong one.</summary>
    public bool IsPickMode => Current is { IsPerson: false, IsUnknown: false };

    public string HintText => IsPickMode
        ? "Alle Gesichter sind ausgewählt. Falsche anklicken, um sie abzuwählen (erneut klicken wählt wieder aus). " +
          "Benennen gibt nur den ausgewählten den Namen; die abgewählten kommen zu Unbekannt und werden dieser Person nicht vorgeschlagen. Doppelklick öffnet das Bild."
        : Current?.IsUnknown == true
            ? "Gesichter ohne Gruppe. Anklicken (Strg oder Umschalt für mehrere), Namen eingeben und Benennen. Doppelklick öffnet das Bild."
            : Current?.IsPerson == true
                ? "Blaues ? = Vorschlag, noch zu bestätigen. Grüner Haken = bestätigt. Rechtsklick auf ein Gesicht, das nicht dazugehört: " +
                  "rotes X (erneut rechtsklicken nimmt es zurück). Speichern bestätigt alle Vorschläge ohne X und entfernt die mit X; " +
                  "sie werden dieser Person nicht wieder vorgeschlagen. Doppelklick öffnet das Bild."
                : "Ohne Markierung gilt eine Aktion für alle Gesichter. Gesichter anklicken (Strg oder Umschalt für mehrere), um nur diese zu benennen oder zu entfernen. Doppelklick öffnet das Bild.";

    private string _nameText = "";
    /// <summary>Name typed or picked for the shown group or person (an existing name merges).</summary>
    public string NameText
    {
        get => _nameText;
        set { if (Set(ref _nameText, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    // ---- pages --------------------------------------------------------------------------------

    private int _page;

    private string _pageText = "";
    /// <summary>"601–1.200 von 3.412"; empty when everything fits on one page.</summary>
    public string PageText { get => _pageText; private set { if (Set(ref _pageText, value)) OnPropertyChanged(nameof(HasPages)); } }
    public bool HasPages => PageText.Length > 0;

    // ---- the picture of a face, next to the faces --------------------------------------------

    private int _previewVersion;
    private FaceViewModel? _previewFace;
    /// <summary>Face whose picture is shown: the first one, or the one clicked last.</summary>
    public FaceViewModel? PreviewFace
    {
        get => _previewFace;
        set
        {
            var old = _previewFace;
            if (!Set(ref _previewFace, value)) return;
            if (old != null) old.IsPreview = false;
            if (value != null) value.IsPreview = true;
            OnPropertyChanged(nameof(PreviewText));
            CommandManager.InvalidateRequerySuggested();
            _ = LoadPreviewAsync(value);
        }
    }

    public string PreviewText => PreviewFace == null ? "" : $"{PreviewFace.Face.Taken:dd.MM.yyyy HH:mm}  ·  {PreviewFace.Face.RelativePath}";

    private ImageSource? _previewImage;
    public ImageSource? PreviewImage { get => _previewImage; private set => Set(ref _previewImage, value); }

    private Rect _previewBox;
    /// <summary>The face in the picture, in the picture's pixels.</summary>
    public Rect PreviewBox { get => _previewBox; private set => Set(ref _previewBox, value); }

    private double _previewStroke = 3;
    public double PreviewStroke { get => _previewStroke; private set => Set(ref _previewStroke, value); }

    private async Task LoadPreviewAsync(FaceViewModel? face)
    {
        var version = ++_previewVersion;
        if (face?.FullPath is not { } path) { PreviewImage = null; return; }
        try
        {
            var image = await Task.Run(() => ThumbnailLoader.LoadUpright(path, 1200));
            if (version != _previewVersion) return;
            double w = image.PixelWidth, h = image.PixelHeight;
            var f = face.Face;
            PreviewBox = new Rect(f.X * w, f.Y * h, f.W * w, f.H * h);
            PreviewStroke = Math.Max(2, Math.Max(w, h) / 250);
            PreviewImage = image;
        }
        catch (Exception)
        {
            if (version == _previewVersion) PreviewImage = null;
        }
    }

    private string _facesText = "";
    public string FacesText { get => _facesText; private set => Set(ref _facesText, value); }

    private bool HasSelection => Faces.Any(f => f.IsSelected);

    private List<long> SelectedIds() => Faces.Where(f => f.IsSelected).Select(f => f.Id).ToList();

    // ---- loading --------------------------------------------------------------------------

    public async Task LoadAsync()
    {
        UpdateModelStatus();
        await RefreshListsAsync(keepCurrent: false);
    }

    /// <summary>Reloads the lists and keeps the shown person or group if it is still there.</summary>
    public Task RefreshAsync() => RefreshListsAsync();

    private void UpdateModelStatus()
    {
        IsModelAvailable = FaceModels.IsAvailable(_modelDirectory);
        ModelStatus = IsModelAvailable
            ? $"{FaceModels.Attribution}. Alles läuft auf diesem PC, keine Bilder verlassen ihn."
            : $"Für die Gesichtserkennung werden einmalig zwei Modelle geladen (ca. {FaceModels.TotalSize / 1024 / 1024} MB). " +
              "Danach läuft alles auf diesem PC, keine Bilder verlassen ihn.";
    }

    /// <param name="selectPerson">Show this person afterwards (after a rename, which may merge into another id).</param>
    private async Task RefreshListsAsync(bool keepCurrent = true, string? selectPerson = null)
    {
        var db = DatabasePath;
        if (!File.Exists(db))
        {
            Persons.Clear(); Groups.Clear(); Faces.Clear(); PersonNames.Clear();
            Stats = "";
            Status = "Noch kein Index. Zuerst \"Gesichter suchen\" (liest dabei auch Zeit und Ort).";
            return;
        }

        try
        {
            var (persons, groups, stats, unknown) = await Task.Run(() =>
            {
                var index = new PhotoIndex(db);
                return (index.Persons(), index.FaceGroups(minFaces: 2, limit: 400), index.FaceStatistics(), index.UnknownFaceCount());
            });

            var current = keepCurrent ? Current : null;
            Persons.Clear();
            PersonNames.Clear();
            foreach (var p in persons)
            {
                Persons.Add(new PeopleEntry(true, p.Id, p.Name, p.Photos.ToString("N0"),
                    p.Unconfirmed > 0 ? $"{p.Unconfirmed:N0} zu prüfen" : null, ToImage(p.Thumbnail), p.Faces));
                PersonNames.Add(p.Name);
            }
            Groups.Clear();
            if (unknown > 0) Groups.Add(new PeopleEntry(false, UnknownId, "Unbekannt", unknown.ToString("N0"), "ohne Gruppe, auf Namen ziehen", null, unknown));
            int number = 1;
            foreach (var g in groups)
                Groups.Add(new PeopleEntry(false, g.Cluster, $"Gruppe {number++}", g.Faces.ToString("N0"), null, ToImage(g.Thumbnail), g.Faces));

            Stats = stats.Faces == 0 && stats.ScannedPictures == 0 ? ""
                : $"{stats.ScannedPictures:N0} Bilder durchsucht  ·  {stats.Faces:N0} Gesichter  ·  {stats.WithPerson:N0} mit Namen  ·  " +
                  $"{stats.Persons:N0} Personen  ·  {groups.Count:N0} unbenannte Gruppen" +
                  (stats.Ignored > 0 ? $"  ·  {stats.Ignored:N0} ignoriert" : "");

            // show the same person or group again, if it still exists
            var again = selectPerson != null ? Persons.FirstOrDefault(p => string.Equals(p.Name, selectPerson, StringComparison.OrdinalIgnoreCase))
                : current == null ? null
                : current.IsPerson ? Persons.FirstOrDefault(p => p.Id == current.Id)
                : Groups.FirstOrDefault(g => g.Id == current.Id);
            // A group that was just named is gone: go on with the next unnamed group.
            again ??= current is { IsPerson: false } ? Groups.FirstOrDefault(g => !g.IsUnknown) ?? Groups.FirstOrDefault() : null;
            _selectedPerson = again is { IsPerson: true } ? again : null;
            _selectedGroup = again is { IsPerson: false } ? again : null;
            OnPropertyChanged(nameof(SelectedPerson));
            OnPropertyChanged(nameof(SelectedGroup));
            ApplyPersonFilter();
            Current = again ?? Persons.FirstOrDefault() ?? Groups.FirstOrDefault();
            if (again == null && Current != null)
            {
                if (Current.IsPerson) { _selectedPerson = Current; OnPropertyChanged(nameof(SelectedPerson)); }
                else { _selectedGroup = Current; OnPropertyChanged(nameof(SelectedGroup)); }
            }
        }
        catch (Exception ex)
        {
            Stats = $"Index kann nicht gelesen werden: {ex.Message}";
        }
    }

    private async Task LoadFacesAsync()
    {
        var version = ++_loadVersion;
        var entry = Current;
        var db = DatabasePath;
        var root = _main.DestinationRoot;
        if (entry == null || !File.Exists(db))
        {
            Faces.Clear();
            FacesText = "";
            PageText = "";
            PreviewFace = null;
            return;
        }
        // after naming or moving faces the last page may be gone
        int pages = Math.Max(1, (entry.FaceCount + PageSize - 1) / PageSize);
        if (_page >= pages) _page = pages - 1;
        int offset = _page * PageSize;

        try
        {
            var faces = await Task.Run(() =>
            {
                var index = new PhotoIndex(db);
                return entry.IsPerson ? index.FacesOfPerson(entry.Id, PageSize, offset)
                    : entry.IsUnknown ? index.UnknownFaces(PageSize, offset)
                    : index.FacesOfGroup(entry.Id, PageSize, offset);
            });
            if (version != _loadVersion) return;
            Faces.Clear();
            bool pick = !entry.IsPerson && !entry.IsUnknown;
            foreach (var f in faces) Faces.Add(new FaceViewModel(f, root, entry.IsPerson, pick));
            int open = Faces.Count(f => f.IsSuggestion);
            UpdateSaveText();
            FacesText = entry.IsPerson
                ? $"{entry.Name}: {entry.Count} Bilder" + (open > 0 ? $", {open:N0} noch zu bestätigen (blaues ?, zuerst)" : ", alle bestätigt")
                : entry.IsUnknown ? $"Unbekannt: {entry.Count} Gesichter ohne Namen und ohne Gruppe, die neuesten zuerst"
                : $"{entry.Name}: {entry.Count} Gesichter, noch ohne Namen";
            PageText = entry.FaceCount > PageSize
                ? $"{offset + 1:N0}–{offset + faces.Count:N0} von {entry.FaceCount:N0}"
                : "";
            PreviewFace = Faces.FirstOrDefault();
            CommandManager.InvalidateRequerySuggested();
        }
        catch (Exception ex)
        {
            FacesText = $"Gesichter können nicht geladen werden: {ex.Message}";
        }
    }

    internal static ImageSource? ToImage(byte[]? jpeg)
    {
        if (jpeg == null || jpeg.Length == 0) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = new MemoryStream(jpeg);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---- scanning -------------------------------------------------------------------------

    /// <summary>Updates time and place first, then looks for faces in new pictures and regroups.
    /// Automatic (after a sync) only once the user has run the first, long scan.</summary>
    /// <param name="indexDone">Time and place were just brought up to date (Analysieren): not again.</param>
    public Task StartScan(bool automatic, bool indexDone = false)
    {
        if (IsBusy || !FaceModels.IsAvailable(_modelDirectory)) return Task.CompletedTask;
        return _running = ScanAsync(automatic, indexDone);
    }

    private async Task ScanAsync(bool automatic, bool indexDone)
    {
        var root = _main.DestinationRoot;
        var db = DatabasePath;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        Progress = 0;
        ProgressText = "";

        try
        {
            if (automatic)
            {
                if (!File.Exists(db) || await Task.Run(() => new PhotoIndex(db).FaceStatistics().ScannedPictures) == 0) return;
            }
            else if (!indexDone)
            {
                Status = "Aktualisiere Zeit und Ort…";
                await _main.Recognition.RunIndexAsync(automatic: false);
                if (cts.IsCancellationRequested || !File.Exists(db)) { Status = "Abgebrochen."; return; }
            }

            Status = "Lade Gesichtsmodelle…";
            _main.Log($"Personen: Gesichtersuche gestartet{(automatic ? " (nach Synch)" : "")}.");
            var modelDir = _modelDirectory;
            _analyzer ??= await Task.Run(() => FaceAnalyzer.Load(modelDir));
            var analyzer = _analyzer;
            Status = "Suche Gesichter…";

            var result = await Task.Run(() => FaceIndexer.Run(
                new PhotoIndex(db), root, analyzer, CrcIndex.For(root),
                progress: p => _dispatcher.BeginInvoke(() => ShowProgress(p)),
                log: m => _main.Log($"Personen: {m}"),
                ct: cts.Token));

            Status = "Gruppiere Gesichter…";
            ProgressText = "";
            var grouping = await Task.Run(() => FaceClusterer.Refresh(new PhotoIndex(db), CancellationToken.None));

            var counts = $"{result.Scanned:N0} Bilder neu durchsucht, {result.Faces:N0} Gesichter gefunden"
                + (result.AlreadyScanned > 0 ? $", {result.AlreadyScanned:N0} schon bekannt" : "")
                + (grouping.Suggested > 0 ? $", {grouping.Suggested:N0} Gesichter bekannten Personen vorgeschlagen" : "")
                + (result.Unreadable > 0 ? $", {result.Unreadable:N0} nicht lesbar" : "")
                + (result.Failed > 0 ? $", {result.Failed:N0} übersprungen (erst Fotos analysieren)" : "");
            Status = result.Completed ? $"Fertig. {counts}." : $"{result.Error}. {counts}. Bereits Gefundenes ist gespeichert.";
            _main.Log($"Personen: {Status}");
        }
        catch (Exception ex)
        {
            Status = $"Fehler: {ex.Message}";
            _main.Log($"Personen: {Status}");
        }
        finally
        {
            IsBusy = false;
            ProgressText = "";
            _cts = null;
        }

        await RefreshListsAsync();
        await _main.Recognition.RefreshAsync();
        await _main.Settings.RefreshAsync();
    }

    private void ShowProgress(FaceScanProgress p)
    {
        if (!IsBusy) return;
        Progress = p.Total > 0 ? 100.0 * p.Done / p.Total : 0;
        ProgressText = $"{p.Done:N0} von {p.Total:N0} Bildern  ·  {p.Scanned:N0} neu durchsucht  ·  {p.Faces:N0} Gesichter";
        if (p.CurrentFile is { } f) Status = $"Suche Gesichter in {f}";
    }

    private async Task DownloadModelsAsync()
    {
        if (IsBusy) return;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        _main.Log("Personen: Lade Gesichtsmodelle aus dem OpenCV Model Zoo (github.com/opencv/opencv_zoo)");
        try
        {
            await FaceModels.DownloadAsync(_modelDirectory, s => _dispatcher.BeginInvoke(() => Status = s), cts.Token);
            Status = "Modelle geladen. \"Gesichter suchen\" durchsucht jetzt das Archiv.";
            _main.Log($"Personen: {Status}");
        }
        catch (OperationCanceledException)
        {
            Status = "Download abgebrochen.";
        }
        catch (Exception ex)
        {
            Status = $"Modelle konnten nicht geladen werden: {ex.Message}";
            _main.Log($"Personen: {Status}");
        }
        finally
        {
            IsBusy = false;
            _cts = null;
            UpdateModelStatus();
        }
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_running is { } t) await Task.WhenAny(t, Task.Delay(TimeSpan.FromSeconds(10)));
    }

    // ---- naming ---------------------------------------------------------------------------

    private async Task NameAsync()
    {
        if (Current is not { } entry) return;
        var name = NameText.Trim();
        var selected = SelectedIds();
        // in a group, the faces the user deselected are someone else: out of the group, to "Unbekannt"
        var deselected = entry is { IsPerson: false, IsUnknown: false } ? Faces.Where(f => !f.IsSelected).Select(f => f.Id).ToList() : [];
        if (!entry.IsPerson && selected.Count == 0) return;
        await ChangeAsync(index =>
        {
            if (selected.Count > 0) index.NameFaces(selected, name, deselected); // only the selected faces
            else index.RenamePerson(entry.Id, name);                           // rename, or merge into an existing name
            FaceClusterer.SuggestPersons(index);                          // other groups may now match this person
        }, selectPerson: entry.IsPerson ? name : null);
        _main.Log($"Personen: \"{name}\" benannt.");
    }

    private Task IgnoreAsync()
    {
        if (Current is not { } entry) return Task.CompletedTask;
        var selected = SelectedIds();
        return selected.Count == 0 ? Task.CompletedTask : ChangeAsync(index => index.IgnoreFaces(selected));
    }

    /// <summary>Whether a face can get the red X (not in "Unbekannt": there is nothing to reject it from).</summary>
    public static bool CanReject(FaceViewModel face) => face.PickMode || face.IsSuggestion || face.IsConfirmed;

    /// <summary>Right mouse button on a face (held and moved over more faces): sets the red X on or off.</summary>
    public void SetRejected(FaceViewModel face, bool rejected)
    {
        if (!CanReject(face) || face.IsRejected == rejected) return;
        face.IsRejected = rejected;
        UpdateSaveText();
        CommandManager.InvalidateRequerySuggested();
    }

    private string _saveText = "Speichern";
    /// <summary>"Speichern (12 bestätigen, 3 entfernen)".</summary>
    public string SaveText { get => _saveText; private set => Set(ref _saveText, value); }

    private void UpdateSaveText()
    {
        int confirm = Faces.Count(f => f.IsSuggestion && !f.IsRejected);
        int remove = Faces.Count(f => f.IsRejected);
        var parts = new List<string>();
        if (confirm > 0) parts.Add($"{confirm:N0} bestätigen");
        if (remove > 0) parts.Add($"{remove:N0} entfernen");
        SaveText = parts.Count == 0 ? "Speichern" : $"Speichern ({string.Join(", ", parts)})";
    }

    /// <summary>The faces of the shown person on this page: suggestions without X are confirmed, faces with X removed
    /// (and not suggested for this person again).</summary>
    private async Task SaveAsync()
    {
        if (Current is not { IsPerson: true } entry) return;
        var confirm = Faces.Where(f => f.IsSuggestion && !f.IsRejected).Select(f => f.Id).ToList();
        var remove = Faces.Where(f => f.IsRejected).Select(f => f.Id).ToList();
        if (confirm.Count == 0 && remove.Count == 0) return;
        bool done = await ChangeAsync(index =>
        {
            if (remove.Count > 0) index.RemoveFromPerson(remove);
            if (confirm.Count > 0) index.ConfirmFaces(confirm);
        });
        if (!done) return;
        Status = $"{entry.Name}: {confirm.Count:N0} bestätigt, {remove.Count:N0} entfernt.";
        _main.Log($"Personen: {Status}");
    }

    private void DeletePerson()
    {
        if (Current is not { IsPerson: true } entry) return;
        var answer = MessageBox.Show(
            $"Den Namen \"{entry.Name}\" löschen? Die Gesichter bleiben erhalten und erscheinen wieder als unbenannte Gruppe.",
            "ImageCommander", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) _ = ChangeAsync(index => index.DeletePerson(entry.Id));
    }

    private void ShowPhotos()
    {
        if (Current is not { IsPerson: true } entry) return;
        _main.Recognition.ShowPerson(entry.Id, entry.Name);
        _main.ShowRecognition();
    }

    /// <summary>Faces dropped onto a name in the person list: they become that person's (confirmed).</summary>
    public async Task AssignFacesAsync(IReadOnlyList<long> faceIds, PeopleEntry person)
    {
        if (!person.IsPerson || faceIds.Count == 0) return;
        if (IsBusy) { Status = "Während der Gesichtersuche kann nichts zugeordnet werden."; return; }
        bool done = await ChangeAsync(index =>
        {
            if (!index.AssignFaces(faceIds, person.Id)) throw new InvalidOperationException($"{person.Name} gibt es nicht mehr.");
            FaceClusterer.SuggestPersons(index);
        });
        if (!done) return;
        Status = faceIds.Count == 1 ? $"1 Gesicht {person.Name} zugeordnet." : $"{faceIds.Count:N0} Gesichter {person.Name} zugeordnet.";
        _main.Log($"Personen: {Status}");
    }

    /// <summary>Applies a change to the index in the background, then reloads the lists.</summary>
    /// <returns>False if nothing was changed (no index, a search running, or an error, shown in the status).</returns>
    private async Task<bool> ChangeAsync(Action<PhotoIndex> change, string? selectPerson = null)
    {
        var db = DatabasePath;
        if (!File.Exists(db) || IsBusy) return false;
        try
        {
            await Task.Run(() => change(new PhotoIndex(db)));
        }
        catch (Exception ex)
        {
            Status = $"Änderung fehlgeschlagen: {ex.Message}";
            return false;
        }

        await RefreshListsAsync(selectPerson: selectPerson);
        await _main.Recognition.RefreshAsync();
        await _main.Settings.RefreshAsync();
        return true;
    }
}
