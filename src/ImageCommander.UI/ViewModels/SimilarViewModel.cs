using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ImageCommander.Logic.Albums;
using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Similar;
using ImageCommander.Logic.Recognition.Content;

namespace ImageCommander.UI.ViewModels;

/// <summary>One picture of a group of similar pictures.</summary>
public sealed class SimilarPictureViewModel : ObservableObject
{
    private readonly SimilarGroupViewModel _group;
    private readonly ThumbnailLoader _thumbnails;

    public SimilarPictureViewModel(SimilarGroupViewModel group, SimilarViewModel owner, ThumbnailLoader thumbnails, string root,
        SimilarityItem item, bool isBest, float? similarity)
    {
        _group = group;
        _thumbnails = thumbnails;
        Item = item;
        IsBest = isBest;
        FullPath = Path.Combine(root, item.RelativePath);
        _exists = File.Exists(FullPath);
        SimilarityText = similarity is { } s ? $"{Math.Clamp(s, 0, 1) * 100:0} % ähnlich" : "";
        OpenCommand = new RelayCommand(Open, () => Exists);
        ShowCommand = new RelayCommand(Show);
        MoreLikeCommand = new RelayCommand(() => _ = owner.ShowMoreLikeAsync(item), () => !owner.IsBusy);
        KeepOnlyThisCommand = new RelayCommand(() => _group.KeepOnly(this), () => Exists && _group.KeepsOne);
        SelectCommand = new RelayCommand(() => owner.Current = this);
    }

    /// <summary>A click on the picture shows it big on the right.</summary>
    public ICommand SelectCommand { get; }

    private bool _isCurrent;
    public bool IsCurrent { get => _isCurrent; internal set => Set(ref _isCurrent, value); }
    internal SimilarGroupViewModel Group => _group;

    public SimilarityItem Item { get; }
    public string RelativePath => Item.RelativePath;
    public string FullPath { get; }
    public string FileName => Path.GetFileName(Item.RelativePath);
    public bool IsBest { get; }
    public string SimilarityText { get; }

    /// <summary>"Beste" in a series (the one to keep), "Ausgewählt" for the picture "Ähnliche im Archiv" started from.</summary>
    public string Badge => !IsBest ? "" : _group.KeepsOne ? "Beste" : "Ausgewählt";

    public string TakenText => Item.Taken.ToString(Item.Source == DateSource.Exif || Item.Taken.TimeOfDay != TimeSpan.Zero
        ? "dd.MM.yyyy HH:mm:ss" : "dd.MM.yyyy", CultureInfo.CurrentCulture);

    /// <summary>"Bewertung 6,2 · unscharf · 4032×3024"</summary>
    public string Info
    {
        get
        {
            var parts = new List<string>();
            if (Item.Aesthetic is { } a) parts.Add($"Bewertung {a.ToString("0.0", CultureInfo.CurrentCulture)}");
            if (!Item.IsSharp) parts.Add("unscharf");
            if (Item.Width is { } w && Item.Height is { } h) parts.Add($"{w}×{h}");
            return string.Join("  ·  ", parts);
        }
    }

    private bool _exists;
    public bool Exists
    {
        get => _exists;
        internal set
        {
            if (!Set(ref _exists, value)) return;
            OnPropertyChanged(nameof(Thumbnail));
            if (!value) MarkedForDelete = false;
        }
    }

    public ImageSource? Thumbnail => Exists
        ? _thumbnails.Get(FullPath, 192, () => OnPropertyChanged(nameof(Thumbnail)))
        : null;

    private bool _markedForDelete;
    /// <summary>Marked to be moved to the recycle bin. A group of similar pictures always keeps one.</summary>
    public bool MarkedForDelete
    {
        get => _markedForDelete;
        set
        {
            if (value && (!Exists || !_group.CanMark(this)))
            {
                OnPropertyChanged(); // refused: the checkbox jumps back
                return;
            }
            if (Set(ref _markedForDelete, value)) _group.MarksChanged();
        }
    }

    public ICommand OpenCommand { get; }
    public ICommand ShowCommand { get; }
    public ICommand MoreLikeCommand { get; }
    public ICommand KeepOnlyThisCommand { get; }

    private void Open()
    {
        try { Process.Start(new ProcessStartInfo(FullPath) { UseShellExecute = true }); } catch { }
    }

    private void Show()
    {
        var target = Exists ? $"/select,\"{FullPath}\"" : $"\"{Path.GetDirectoryName(FullPath)}\"";
        try { Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true }); } catch { }
    }
}

/// <summary>Pictures taken close together that look alike (or, in "Ähnliche im Archiv", the hits for one picture).</summary>
public sealed class SimilarGroupViewModel : ObservableObject
{
    private readonly SimilarViewModel _owner;

    /// <param name="keepsOne">A group of similar pictures always keeps one; the hits of "Ähnliche im Archiv" need not.</param>
    public SimilarGroupViewModel(SimilarViewModel owner, ThumbnailLoader thumbnails, string root, string header,
        IEnumerable<(SimilarityItem Item, bool IsBest, float? Similarity)> pictures, bool keepsOne)
    {
        _owner = owner;
        Header = header;
        KeepsOne = keepsOne;
        Pictures = pictures.Select(p => new SimilarPictureViewModel(this, owner, thumbnails, root, p.Item, p.IsBest, p.Similarity)).ToList();
        DeleteMarkedCommand = new RelayCommand(() => _ = _owner.DeleteMarkedAsync([this]), () => MarkedCount > 0 && !_owner.IsBusy);
        KeepBestCommand = new RelayCommand(KeepBest, () => KeepsOne && ExistingCount > 1);
        MarkAllCommand = new RelayCommand(MarkAll, () => !KeepsOne && Pictures.Any(p => p.Exists && !p.MarkedForDelete));
    }

    /// <summary>"Alle markieren" in Aufräumen: every picture of the group (shown only where none must be kept).</summary>
    public ICommand MarkAllCommand { get; }

    private void MarkAll()
    {
        foreach (var p in Pictures.Where(p => p.Exists)) p.MarkedForDelete = true;
    }

    public string Header { get; }
    public bool KeepsOne { get; }
    public IReadOnlyList<SimilarPictureViewModel> Pictures { get; }
    public int ExistingCount => Pictures.Count(p => p.Exists);
    public int MarkedCount => Pictures.Count(p => p.MarkedForDelete);
    public string DeleteLabel => MarkedCount > 0 ? $"{MarkedCount} markierte löschen" : "Markierte löschen";

    public ICommand DeleteMarkedCommand { get; }
    public ICommand KeepBestCommand { get; }

    internal bool CanMark(SimilarPictureViewModel picture) =>
        !KeepsOne || Pictures.Any(p => p != picture && p.Exists && !p.MarkedForDelete);

    internal void KeepOnly(SimilarPictureViewModel keep)
    {
        if (!keep.Exists) return;
        keep.MarkedForDelete = false;
        foreach (var p in Pictures)
            if (p != keep && p.Exists) p.MarkedForDelete = true;
    }

    /// <summary>Marks all but the best picture (if it is gone: the best of those left).</summary>
    internal void KeepBest()
    {
        var keep = Pictures.FirstOrDefault(p => p.IsBest && p.Exists)
                   ?? Pictures.Where(p => p.Exists).Select(p => p.Item).ToList() switch
                   {
                       { Count: > 0 } left => Pictures.First(p => p.Item == SimilarPictures.PickBest(left)),
                       _ => null,
                   };
        if (keep != null) KeepOnly(keep);
    }

    internal void MarksChanged()
    {
        OnPropertyChanged(nameof(MarkedCount));
        OnPropertyChanged(nameof(DeleteLabel));
        if (_owner.BatchingMarks) return;
        CommandManager.InvalidateRequerySuggested();
        _owner.MarksChanged();
    }

    internal void PicturesChanged()
    {
        OnPropertyChanged(nameof(ExistingCount));
        MarksChanged();
    }
}

/// <summary>"Ähnliche Bilder": series of pictures taken close together that look alike (bursts, the same motif taken
/// several times, recompressed copies), and the pictures of the whole archive that look like a chosen one.
/// Compares what the rating (Analyse → Bewertung) stores: a difference hash and the CLIP embedding.</summary>
public sealed class SimilarViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly Dispatcher _dispatcher;
    private readonly ThumbnailLoader _thumbnails;
    private List<SimilarGroupViewModel> _groups = [];
    private List<SimilarityItem>? _items; // loaded once per search, also used by "Ähnliche im Archiv"
    private CancellationTokenSource? _cts;
    private Task? _running;

    public SimilarViewModel(MainViewModel main, Dispatcher dispatcher)
    {
        _main = main;
        _dispatcher = dispatcher;
        _thumbnails = new ThumbnailLoader(dispatcher);
        FindCommand = new RelayCommand(() => _running = FindAsync(), () => !IsBusy);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        BackCommand = new RelayCommand(Back, () => IsMoreLike && !IsBusy);
        MarkAllButBestCommand = new RelayCommand(MarkAllButBest, () => !IsBusy && !IsMoreLike && _groups.Any(g => g.ExistingCount > 1));
        DeleteAllMarkedCommand = new RelayCommand(() => _ = DeleteMarkedAsync(Groups), () => !IsBusy && MarkedCount > 0);
        FindJunkCommand = new RelayCommand(() => _running = FindJunkAsync(), () => !IsBusy);
    }

    /// <summary>"Aufräumen": screenshots, documents, memes, accidental and blurry shots.</summary>
    public ICommand FindJunkCommand { get; }

    private async Task FindJunkAsync()
    {
        if (IsBusy) return;
        var db = DatabasePath;
        if (!File.Exists(db))
        {
            Status = "Das Archiv ist noch nicht analysiert (Analyse → Zeit, Ort und Bewertung).";
            return;
        }
        var root = Root;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        Status = "Lade Inhaltsmodell…";
        try
        {
            var encoder = await _main.Content.GetAsync(st => Status = st, cts.Token);
            if (encoder == null) return;
            Status = "Suche Bildschirmfotos, Dokumente, Sprüche, versehentliche und unscharfe Bilder…";
            var (count, hits) = await Task.Run(() =>
            {
                var prompts = JunkFinder.Embed(encoder.Embed);
                var all = _items ?? new PhotoIndex(db).SimilarityItems(cts.Token);
                _items = all;
                return (all.Count, JunkFinder.Find(all, prompts, ct: cts.Token));
            });
            var kinds = JunkFinder.Kinds.Append(JunkFinder.Blurry).ToList();
            var groups = kinds
                .Select(k => (Kind: k, Hits: hits.Where(h => h.Kind == k).OrderByDescending(h => h.Confidence).ThenByDescending(h => h.Picture.Taken).ToList()))
                .Where(x => x.Hits.Count > 0)
                .Select(x => new SimilarGroupViewModel(this, _thumbnails, root,
                    $"{x.Kind.Name}  ·  {x.Hits.Count:N0} Bilder  ·  {x.Kind.Description}",
                    x.Hits.Select(h => (h.Picture, false, (float?)null)), keepsOne: false))
                .ToList();
            MoreLikeHeader = "Aufräumen";
            IsMoreLike = true;
            ShowList(groups);
            Summary = groups.Count == 0 ? "Nichts zum Aufräumen gefunden." : $"{hits.Count:N0} Kandidaten zum Aufräumen, sicherste zuerst";
            Status = $"{count:N0} bewertete Bilder geprüft. Nichts wird von selbst gelöscht: Bilder prüfen, markieren (oder „Alle markieren“) und dann löschen.";
            _main.Log($"Aufräumen: {hits.Count:N0} Kandidaten ({string.Join(", ", hits.GroupBy(h => h.Kind.Name).Select(g => $"{g.Key} {g.Count()}"))}).");
        }
        catch (OperationCanceledException)
        {
            Status = "Abgebrochen.";
        }
        catch (Exception ex)
        {
            Status = $"Fehler: {ex.Message}";
            _main.Log($"Aufräumen: {Status}");
        }
        finally
        {
            IsBusy = false;
            _cts = null;
        }
    }

    public ObservableCollection<SimilarGroupViewModel> Groups { get; } = new();

    public ICommand FindCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand BackCommand { get; }
    public ICommand MarkAllButBestCommand { get; }
    public ICommand DeleteAllMarkedCommand { get; }

    // ---- options --------------------------------------------------------------------------

    private static readonly (string Label, TimeSpan Window)[] Windows =
    [
        ("1 Minute", TimeSpan.FromMinutes(1)),
        ("5 Minuten", TimeSpan.FromMinutes(5)),
        ("15 Minuten", TimeSpan.FromMinutes(15)),
        ("1 Stunde", TimeSpan.FromHours(1)),
        ("1 Tag", TimeSpan.FromDays(1)),
    ];

    public IReadOnlyList<string> WindowLabels { get; } = Windows.Select(w => w.Label).ToList();

    private int _windowIndex = 1;
    /// <summary>How far apart two pictures may be taken to count as one series.</summary>
    public int WindowIndex { get => _windowIndex; set => Set(ref _windowIndex, Math.Clamp(value, 0, Windows.Length - 1)); }

    public IReadOnlyList<string> StrictnessLabels { get; } = ["Streng (fast gleich)", "Normal", "Locker (gleiche Szene)"];

    private int _strictnessIndex = 1;
    public int StrictnessIndex { get => _strictnessIndex; set => Set(ref _strictnessIndex, Math.Clamp(value, 0, 2)); }

    private bool _preferSameTime = true;
    /// <summary>"Ähnliche im Archiv": pictures taken around the same time move up.</summary>
    public bool PreferSameTime { get => _preferSameTime; set => Set(ref _preferSameTime, value); }

    private SimilarityOptions Options
    {
        get
        {
            var window = Windows[WindowIndex].Window;
            return StrictnessIndex switch
            {
                0 => SimilarityOptions.Strict(window),
                2 => SimilarityOptions.Loose(window),
                _ => SimilarityOptions.Normal(window),
            };
        }
    }

    // ---- state ----------------------------------------------------------------------------

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set { if (Set(ref _isBusy, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    private string _status = "";
    public string Status { get => _status; private set => Set(ref _status, value); }

    private string _stats = "";
    /// <summary>How many rated pictures have the data the comparison needs.</summary>
    public string Stats { get => _stats; private set => Set(ref _stats, value); }

    private string _summary = "";
    public string Summary { get => _summary; private set => Set(ref _summary, value); }

    private bool _isMoreLike;
    /// <summary>Showing the hits of "Ähnliche im Archiv" instead of the groups.</summary>
    public bool IsMoreLike
    {
        get => _isMoreLike;
        private set { if (Set(ref _isMoreLike, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    internal bool BatchingMarks { get; private set; }

    public int MarkedCount => Groups.Sum(g => g.MarkedCount);
    public string DeleteAllLabel => MarkedCount > 0 ? $"Alle markierten löschen ({MarkedCount})" : "Alle markierten löschen";

    internal void MarksChanged()
    {
        OnPropertyChanged(nameof(MarkedCount));
        OnPropertyChanged(nameof(DeleteAllLabel));
    }

    // ---- big preview of the picture clicked last --------------------------------------------

    private int _previewVersion;
    private SimilarPictureViewModel? _current;
    /// <summary>The picture shown big on the right (clicked last; arrow keys move on).</summary>
    public SimilarPictureViewModel? Current
    {
        get => _current;
        set
        {
            if (_current == value) return;
            if (_current != null) _current.IsCurrent = false;
            _current = value;
            if (value != null) value.IsCurrent = true;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasCurrent));
            _ = LoadPreviewAsync(value);
        }
    }

    public bool HasCurrent => Current != null;

    private ImageSource? _preview;
    public ImageSource? Preview { get => _preview; private set => Set(ref _preview, value); }

    private string _previewNote = "Ein Bild anklicken, um es hier groß zu sehen.";
    public string PreviewNote { get => _previewNote; private set => Set(ref _previewNote, value); }

    private async Task LoadPreviewAsync(SimilarPictureViewModel? picture)
    {
        var version = ++_previewVersion;
        Preview = null;
        PreviewNote = picture == null ? "Ein Bild anklicken, um es hier groß zu sehen." : "";
        if (picture == null) return;
        if (!picture.Exists)
        {
            PreviewNote = "Das Bild ist gelöscht.";
            return;
        }
        try
        {
            var image = await Task.Run(() => ThumbnailLoader.LoadUpright(picture.FullPath, 1600));
            if (version == _previewVersion) Preview = image;
        }
        catch (Exception)
        {
            if (version == _previewVersion) PreviewNote = "Keine Vorschau möglich.";
        }
    }

    /// <summary>Left/right (or up/down) arrow: the previous or next picture, across the groups.</summary>
    public void MoveCurrent(int step)
    {
        var all = Groups.SelectMany(g => g.Pictures).ToList();
        if (all.Count == 0) return;
        int i = Current == null ? -1 : all.IndexOf(Current);
        Current = all[Math.Clamp(i < 0 ? 0 : i + step, 0, all.Count - 1)];
    }

    /// <summary>Space or Delete: mark or unmark the current picture.</summary>
    public void ToggleCurrentMark()
    {
        if (Current is { } c) c.MarkedForDelete = !c.MarkedForDelete;
    }

    private string Root => _main.DestinationRoot;
    private string DatabasePath => Path.Combine(Root, PhotoIndex.FileName);

    /// <summary>Another archive was chosen, or hidden persons changed: the shown groups are out of date.</summary>
    public void Reset()
    {
        if (IsBusy) return;
        _items = null;
        _groups = [];
        Groups.Clear();
        Current = null;
        IsMoreLike = false;
        Summary = "";
        MarksChanged();
        Status = "\"Ähnliche suchen\" findet Serien von Bildern, die kurz nacheinander aufgenommen wurden und sich gleichen.";
        _ = RefreshStatsAsync();
    }

    public async Task RefreshStatsAsync()
    {
        var db = DatabasePath;
        if (!File.Exists(db))
        {
            Stats = "Das Archiv ist noch nicht analysiert (Analyse → Zeit, Ort und Bewertung).";
            return;
        }
        try
        {
            var s = await Task.Run(() => new PhotoIndex(db).SimilarityStatistics());
            Stats = s.Rated == 0
                ? "Noch keine Bilder bewertet. Ähnliche Bilder vergleicht, was die Bewertung speichert: Analyse → Zeit, Ort und Bewertung, mit „Bewertung“."
                : s.WithHash == s.Rated
                    ? $"Alle {s.Rated:N0} bewerteten Bilder können verglichen werden."
                    : $"{s.WithHash:N0} von {s.Rated:N0} bewerteten Bildern können verglichen werden. Die übrigen wurden bewertet, bevor es " +
                      "diese Suche gab: Analyse → „Ähnlichkeit ergänzen“ bewertet sie noch einmal (dauert etwa so lange wie die erste Bewertung).";
        }
        catch (Exception ex)
        {
            Stats = $"Index kann nicht gelesen werden: {ex.Message}";
        }
    }

    // ---- searching ------------------------------------------------------------------------

    private async Task FindAsync()
    {
        if (IsBusy) return;
        var db = DatabasePath;
        if (!File.Exists(db))
        {
            Status = "Das Archiv ist noch nicht analysiert (Analyse → Zeit, Ort und Bewertung).";
            return;
        }
        var options = Options;
        var root = Root;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        Status = "Lade Bilder…";
        try
        {
            var (items, groups) = await Task.Run(() =>
            {
                var all = new PhotoIndex(db).SimilarityItems(cts.Token);
                _dispatcher.BeginInvoke(() => { if (IsBusy) Status = $"Vergleiche {all.Count:N0} Bilder…"; });
                return (all, SimilarPictures.FindGroups(all, options, cts.Token));
            });
            _items = items;
            ShowGroups(root, groups);
            int pictures = groups.Sum(g => g.Pictures.Count);
            Status = items.Count == 0
                ? "Keine Bilder zum Vergleichen. Erst Analyse → Zeit, Ort und Bewertung mit „Bewertung“."
                : $"Fertig. {items.Count:N0} Bilder verglichen.";
            _main.Log($"Ähnliche Bilder: {groups.Count:N0} Serien mit {pictures:N0} Bildern ({WindowLabels[WindowIndex]}, {StrictnessLabels[StrictnessIndex]}).");
        }
        catch (OperationCanceledException)
        {
            Status = "Abgebrochen.";
        }
        catch (Exception ex)
        {
            Status = $"Fehler: {ex.Message}";
            _main.Log($"Ähnliche Bilder: {Status}");
        }
        finally
        {
            IsBusy = false;
            _cts = null;
        }
        await RefreshStatsAsync();
    }

    private void ShowGroups(string root, IReadOnlyList<SimilarGroup> groups)
    {
        _groups = groups.Select(g => new SimilarGroupViewModel(this, _thumbnails, root, GroupHeader(g),
            g.Pictures.Select(p => (p, p == g.Best, (float?)null)), keepsOne: true)).ToList();
        IsMoreLike = false;
        ShowList(_groups);
        UpdateSummary();
    }

    private static string GroupHeader(SimilarGroup g)
    {
        var first = g.First;
        var last = g.Last;
        var time = first.Date == last.Date
            ? first == last ? $"{first:dd.MM.yyyy HH:mm}" : $"{first:dd.MM.yyyy HH:mm}–{last:HH:mm}"
            : $"{first:dd.MM.yyyy HH:mm} – {last:dd.MM.yyyy HH:mm}";
        var place = g.Pictures.Select(p => p.Place).FirstOrDefault(p => p != null);
        return $"{time}{(place != null ? "  ·  " + place : "")}  ·  {g.Pictures.Count} Bilder";
    }

    private void ShowList(IEnumerable<SimilarGroupViewModel> groups)
    {
        Groups.Clear();
        foreach (var g in groups) Groups.Add(g);
        MarksChanged();
        Current = Groups.FirstOrDefault()?.Pictures.FirstOrDefault();
    }

    private void UpdateSummary()
    {
        var open = _groups.Where(g => g.ExistingCount > 1).ToList();
        Summary = open.Count == 0
            ? "Keine Serien ähnlicher Bilder gefunden."
            : $"{open.Count:N0} Serien  ·  {open.Sum(g => g.ExistingCount):N0} Bilder, davon {open.Sum(g => g.ExistingCount - 1):N0} neben dem besten";
    }

    // ---- "Ähnliche im Archiv" ---------------------------------------------------------------

    private string _moreLikeHeader = "";
    public string MoreLikeHeader { get => _moreLikeHeader; private set => Set(ref _moreLikeHeader, value); }

    internal async Task ShowMoreLikeAsync(SimilarityItem target)
    {
        if (IsBusy) return;
        var db = DatabasePath;
        var root = Root;
        float timeWeight = PreferSameTime ? 0.05f : 0f;
        IsBusy = true;
        Status = "Suche ähnliche Bilder im ganzen Archiv…";
        try
        {
            var items = _items;
            var hits = await Task.Run(() =>
            {
                items ??= new PhotoIndex(db).SimilarityItems();
                return SimilarPictures.MoreLike(target, items, limit: 60, timeWeight);
            });
            _items = items;
            var header = $"Ähnlich wie {Path.GetFileName(target.RelativePath)} ({target.Taken:dd.MM.yyyy})";
            var group = new SimilarGroupViewModel(this, _thumbnails, root, header,
                new[] { (target, true, (float?)null) }.Concat(hits.Select(h => (h.Picture, false, (float?)h.Similarity))),
                keepsOne: false);
            MoreLikeHeader = header;
            IsMoreLike = true;
            ShowList([group]);
            Status = target.Embedding == null
                ? "Dieses Bild hat noch keine KI-Merkmale (Analyse → „Ähnlichkeit ergänzen“); verglichen wurde nur der Bild-Hash."
                : $"Die {hits.Count} ähnlichsten Bilder im Archiv" + (timeWeight > 0 ? ", zeitnah aufgenommene bevorzugt." : ".");
        }
        catch (Exception ex)
        {
            Status = $"Fehler: {ex.Message}";
            _main.Log($"Ähnliche Bilder: {Status}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Back()
    {
        IsMoreLike = false;
        ShowList(_groups);
        UpdateSummary();
        Status = "";
    }

    // ---- deleting -------------------------------------------------------------------------

    private void MarkAllButBest()
    {
        BatchingMarks = true;
        try
        {
            foreach (var g in _groups.Where(g => g.ExistingCount > 1)) g.KeepBest();
        }
        finally
        {
            BatchingMarks = false;
            MarksChanged();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>Moves the marked pictures to the recycle bin, after asking. A series always keeps a picture.</summary>
    internal async Task DeleteMarkedAsync(IEnumerable<SimilarGroupViewModel> groups)
    {
        if (IsBusy) return;
        var plan = groups
            .Select(g => (Group: g, Pictures: g.Pictures.Where(p => p.MarkedForDelete && p.Exists).ToList()))
            .Where(x => x.Pictures.Count > 0)
            .ToList();
        if (plan.Count == 0) return;
        if (plan.Any(x => x.Group.KeepsOne && x.Group.ExistingCount - x.Pictures.Count < 1))
        {
            MessageBox.Show("In einer Serie wäre kein Bild mehr übrig. Es wurde nichts gelöscht.", "ImageCommander",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var pictures = plan.SelectMany(x => x.Pictures).DistinctBy(p => p.FullPath, StringComparer.OrdinalIgnoreCase).ToList();
        var preview = string.Join("\n", pictures.Take(10).Select(p => "  " + p.RelativePath))
                      + (pictures.Count > 10 ? $"\n  … und {pictures.Count - 10} weitere" : "");
        if (MessageBox.Show($"{pictures.Count} Bild(er) in den Papierkorb verschieben?\n\n{preview}",
                "Ähnliche Bilder löschen", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        IsBusy = true;
        Status = "Verschiebe Bilder in den Papierkorb…";
        var paths = pictures.Select(p => (p.FullPath, p.RelativePath)).ToList();
        int deleted = 0, failed = 0;
        try
        {
            (deleted, failed) = await RunOnStaThread(() => DeleteFiles(paths));
        }
        catch (Exception ex)
        {
            _main.Log($"Ähnliche Bilder: Fehler beim Löschen: {ex.Message}");
        }
        finally
        {
            var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            BatchingMarks = true;
            try
            {
                // the same file can be in a series and in the hits of "Ähnliche im Archiv"
                foreach (var g in _groups.Concat(Groups).Distinct())
                {
                    foreach (var p in g.Pictures.Where(p => p.Exists && !File.Exists(p.FullPath)))
                    {
                        p.Exists = false;
                        gone.Add(p.RelativePath);
                    }
                    g.PicturesChanged();
                }
            }
            finally { BatchingMarks = false; }
            _items?.RemoveAll(i => gone.Contains(i.RelativePath));
            MarksChanged();
            UpdateSummary();
            IsBusy = false;
        }

        Status = $"{deleted} Bild(er) in den Papierkorb verschoben" + (failed > 0 ? $", {failed} nicht gelöscht (siehe Log)" : "")
                 + ". Bilder ansehen zeigt sie bis zur nächsten Analyse noch an.";
        _main.Log($"Ähnliche Bilder: {Status}");
    }

    private (int Deleted, int Failed) DeleteFiles(IReadOnlyList<(string FullPath, string RelativePath)> files)
    {
        int deleted = 0, failed = 0;
        foreach (var (full, relative) in files)
        {
            try
            {
                RecycleBin.Delete(full);
                deleted++;
                _main.Log($"Ähnliche Bilder: in den Papierkorb: {relative}");
            }
            catch (Exception ex)
            {
                failed++;
                _main.Log($"Ähnliche Bilder: {relative} konnte nicht gelöscht werden: {ex.Message}");
            }
        }
        return (deleted, failed);
    }

    /// <summary>The shell's file operations expect a single-threaded apartment, which pool threads are not.</summary>
    private static Task<T> RunOnStaThread<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(work()); }
            catch (Exception ex) { tcs.SetException(ex); }
        }) { IsBackground = true, Name = "Ähnliche löschen" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_running is { } t) await Task.WhenAny(t, Task.Delay(TimeSpan.FromSeconds(10)));
    }
}
