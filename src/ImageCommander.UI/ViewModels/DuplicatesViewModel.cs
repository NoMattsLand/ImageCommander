using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ImageCommander.Logic.Albums;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Import;

namespace ImageCommander.UI.ViewModels;

public sealed class DuplicateFileViewModel : ObservableObject
{
    private readonly DuplicateGroupViewModel _group;
    private readonly ThumbnailLoader _thumbnails;

    public DuplicateFileViewModel(DuplicateGroupViewModel group, ThumbnailLoader thumbnails, string root, string relativePath)
    {
        _group = group;
        _thumbnails = thumbnails;
        RelativePath = relativePath;
        FullPath = Path.Combine(root, relativePath);
        _exists = File.Exists(FullPath);
        IsPicture = MediaFiles.IsPicture(relativePath);
        ShowCommand = new RelayCommand(Show);
        OpenCommand = new RelayCommand(Open, () => Exists);
        KeepOnlyThisCommand = new RelayCommand(() => _group.KeepOnly(this), () => Exists);
    }

    public string RelativePath { get; }
    public string FullPath { get; }
    public string FileName => Path.GetFileName(RelativePath);
    public string Folder => Path.GetDirectoryName(RelativePath) is { Length: > 0 } d ? d : "(Archivordner)";
    public bool IsPicture { get; }

    private bool _exists;
    public bool Exists
    {
        get => _exists;
        internal set
        {
            if (!Set(ref _exists, value)) return;
            OnPropertyChanged(nameof(State));
            OnPropertyChanged(nameof(Thumbnail));
            if (!value) MarkedForDelete = false;
        }
    }

    public string State => Exists ? "vorhanden" : "gelöscht";

    public ImageSource? Thumbnail => Exists && IsPicture
        ? _thumbnails.Get(FullPath, 192, () => OnPropertyChanged(nameof(Thumbnail)))
        : null;

    private bool _markedForDelete;
    /// <summary>Marked to be deleted. A group always keeps at least one existing file unmarked.</summary>
    public bool MarkedForDelete
    {
        get => _markedForDelete;
        set
        {
            if (value && (!Exists || !_group.CanMark(this)))
            {
                // refused: let the checkbox jump back
                OnPropertyChanged();
                return;
            }
            if (Set(ref _markedForDelete, value)) _group.MarksChanged();
        }
    }

    public ICommand ShowCommand { get; }
    public ICommand OpenCommand { get; }
    public ICommand KeepOnlyThisCommand { get; }

    private void Show()
    {
        var target = Exists ? $"/select,\"{FullPath}\"" : $"\"{Path.GetDirectoryName(FullPath)}\"";
        try { Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true }); } catch { }
    }

    private void Open()
    {
        try { Process.Start(new ProcessStartInfo(FullPath) { UseShellExecute = true }); } catch { }
    }
}

public sealed class DuplicateGroupViewModel : ObservableObject
{
    private readonly DuplicatesViewModel _owner;

    public DuplicateGroupViewModel(DuplicatesViewModel owner, ThumbnailLoader thumbnails, string root, DuplicateGroup group)
    {
        _owner = owner;
        Crc = group.Crc;
        Size = group.Size;
        Files = group.Files.Select(f => new DuplicateFileViewModel(this, thumbnails, root, f)).ToList();
        DeleteMarkedCommand = new RelayCommand(() => _owner.DeleteMarked([this]), () => MarkedCount > 0);
    }

    public string Crc { get; }
    public long Size { get; }
    public IReadOnlyList<DuplicateFileViewModel> Files { get; }
    public int ExistingCount => Files.Count(f => f.Exists);
    public int MarkedCount => Files.Count(f => f.MarkedForDelete);
    public string Header => $"CRC {Crc}  ·  {PhoneImporter.FormatBytes(Size)}  ·  {Files.Count} Namen, {ExistingCount} vorhanden";
    public string DeleteLabel => MarkedCount > 0 ? $"{MarkedCount} markierte löschen" : "Markierte löschen";

    public ICommand DeleteMarkedCommand { get; }

    /// <summary>True if marking <paramref name="file"/> still leaves an existing, unmarked file in the group.</summary>
    internal bool CanMark(DuplicateFileViewModel file) =>
        Files.Any(f => f != file && f.Exists && !f.MarkedForDelete);

    internal void KeepOnly(DuplicateFileViewModel keep)
    {
        if (!keep.Exists) return;
        keep.MarkedForDelete = false;
        foreach (var f in Files)
            if (f != keep && f.Exists) f.MarkedForDelete = true;
    }

    internal void MarksChanged()
    {
        OnPropertyChanged(nameof(MarkedCount));
        OnPropertyChanged(nameof(DeleteLabel));
        CommandManager.InvalidateRequerySuggested();
        _owner.MarksChanged();
    }

    internal void FilesChanged()
    {
        OnPropertyChanged(nameof(ExistingCount));
        OnPropertyChanged(nameof(Header));
        MarksChanged();
    }
}

public sealed class DuplicatesViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly Dispatcher _dispatcher;
    private List<DuplicateGroupViewModel> _all = new();
    private CancellationTokenSource? _cts;
    private Task? _running;

    public DuplicatesViewModel(MainViewModel main, Dispatcher dispatcher)
    {
        _main = main;
        _dispatcher = dispatcher;
        ScanCommand = new RelayCommand(() => _running = ScanAsync(), () => !IsScanning);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsScanning);
        OpenIndexCommand = new RelayCommand(OpenIndex);
        DeleteAllMarkedCommand = new RelayCommand(() => DeleteMarked(_all), () => MarkedCount > 0 && !IsScanning);
        _thumbnails = new ThumbnailLoader(dispatcher);
    }

    private readonly ThumbnailLoader _thumbnails;

    public ObservableCollection<DuplicateGroupViewModel> Groups { get; } = new();

    public ICommand ScanCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand OpenIndexCommand { get; }
    public ICommand DeleteAllMarkedCommand { get; }

    public int MarkedCount => _all.Sum(g => g.MarkedCount);
    public string DeleteAllLabel => MarkedCount > 0 ? $"Alle markierten löschen ({MarkedCount})" : "Alle markierten löschen";

    internal void MarksChanged()
    {
        OnPropertyChanged(nameof(MarkedCount));
        OnPropertyChanged(nameof(DeleteAllLabel));
    }

    /// <summary>Moves the marked files of <paramref name="groups"/> to the recycle bin, after asking.
    /// Each group keeps at least one file: marking refuses the last one, and this checks again.</summary>
    internal void DeleteMarked(IEnumerable<DuplicateGroupViewModel> groups)
    {
        var plan = groups
            .Select(g => (Group: g, Files: g.Files.Where(f => f.MarkedForDelete && f.Exists).ToList()))
            .Where(x => x.Files.Count > 0)
            .ToList();
        if (plan.Count == 0) return;

        // safety net: never delete every existing copy of a group
        foreach (var (g, files) in plan)
            if (g.Files.Count(f => f.Exists) - files.Count < 1)
            {
                MessageBox.Show($"In der Gruppe CRC {g.Crc} wäre keine Datei mehr übrig. Es wurde nichts gelöscht.",
                    "ImageCommander", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

        int count = plan.Sum(x => x.Files.Count);
        var preview = string.Join("\n", plan.SelectMany(x => x.Files).Take(10).Select(f => "  " + f.RelativePath))
            + (count > 10 ? $"\n  … und {count - 10} weitere" : "");
        if (MessageBox.Show($"{count} Datei(en) in den Papierkorb verschieben?\n\n{preview}\n\nVon jeder Gruppe bleibt mindestens eine Datei erhalten.",
                "Duplikate löschen", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        int deleted = 0, failed = 0;
        foreach (var (g, files) in plan)
        {
            foreach (var f in files)
            {
                try
                {
                    RecycleBin.Delete(f.FullPath);
                    deleted++;
                    _main.Log($"Duplikate: in den Papierkorb: {f.RelativePath}");
                }
                catch (Exception ex)
                {
                    failed++;
                    _main.Log($"Duplikate: {f.RelativePath} konnte nicht gelöscht werden: {ex.Message}");
                }
                f.Exists = File.Exists(f.FullPath);
            }
            g.FilesChanged();
        }

        UpdateSummary();
        Status = $"{deleted} Datei(en) in den Papierkorb verschoben" + (failed > 0 ? $", {failed} nicht gelöscht (siehe Log)." : ".");
        _main.Log($"Duplikate: {Status}");
    }

    public string Root => _main.DestinationRoot;
    public string IndexPath => Path.Combine(Root, CrcIndex.FileName);

    private bool _isScanning;
    public bool IsScanning
    {
        get => _isScanning;
        private set { if (Set(ref _isScanning, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    private bool _onlyOpen;
    /// <summary>Only groups where more than one file still exists, i.e. where something can be cleaned up.</summary>
    public bool OnlyOpen
    {
        get => _onlyOpen;
        set { if (Set(ref _onlyOpen, value)) ApplyFilter(); }
    }

    private double _progress;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }

    private string _progressText = "";
    public string ProgressText { get => _progressText; private set => Set(ref _progressText, value); }

    private string _status = "Noch nicht gesucht. Beim ersten Mal wird jede Datei gelesen, danach nur neue oder geänderte.";
    public string Status { get => _status; private set => Set(ref _status, value); }

    private string _summary = "";
    public string Summary { get => _summary; private set => Set(ref _summary, value); }

    /// <summary>Shows the groups stored in the index without scanning.</summary>
    public async Task LoadAsync()
    {
        OnPropertyChanged(nameof(Root));
        OnPropertyChanged(nameof(IndexPath));
        if (IsScanning) return; // the scan shows its result when done
        var root = Root;
        try
        {
            var (groups, count) = await Task.Run(() =>
            {
                var index = CrcIndex.For(root);
                return (index.Groups, index.Count);
            });
            ShowGroups(root, groups);
            if (count > 0 && !IsScanning)
                Status = $"{count} CRCs im Cache. \"Duplikate suchen\" prüft neue und geänderte Dateien.";
        }
        catch (Exception ex)
        {
            Status = $"CRC-Datei kann nicht gelesen werden: {ex.Message}";
        }
    }

    private async Task ScanAsync()
    {
        if (IsScanning) return;
        var root = Root;
        var includeVideos = _main.IncludeVideos;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsScanning = true;
        Progress = 0;
        Status = "Suche Dateien…";
        _main.Log($"Duplikatsuche gestartet in {root}");

        try
        {
            var result = await Task.Run(() => DuplicateScanner.Scan(
                CrcIndex.For(root), includeVideos,
                progress: p => _dispatcher.BeginInvoke(() => ShowProgress(p)),
                log: m => _main.Log($"Duplikate: {m}"),
                ct: cts.Token));

            ShowGroups(root, result.Groups);
            var counts = $"{result.FilesScanned} Dateien geprüft, {result.Hashed} neu berechnet, {result.FromCache} aus dem Cache"
                + (result.Failed > 0 ? $", {result.Failed} nicht lesbar" : "");
            Status = result.Completed
                ? $"Fertig. {counts}. {result.NewDuplicateGroups} neue Duplikatgruppe(n)." + (result.Error != null ? " " + result.Error : "")
                : $"{result.Error}. {counts}. Bereits berechnete CRCs sind gespeichert.";
            _main.Log($"Duplikate: {Status}");
        }
        catch (Exception ex)
        {
            Status = $"Fehler: {ex.Message}";
            _main.Log($"Duplikate: {Status}");
        }
        finally
        {
            IsScanning = false;
            ProgressText = "";
            _cts = null;
        }
    }

    private void ShowProgress(DuplicateScanProgress p)
    {
        if (!IsScanning) return;
        Progress = p.FilesTotal > 0 ? 100.0 * p.FilesDone / p.FilesTotal : 0;
        ProgressText = $"{p.FilesDone:N0} von {p.FilesTotal:N0} Dateien  ·  {p.Hashed:N0} neu berechnet ({PhoneImporter.FormatBytes(p.BytesHashed)})  ·  {p.FromCache:N0} aus dem Cache";
        Status = p.CurrentFile is { } f ? $"Berechne CRC: {f}" : "Prüfe…";
    }

    private void ShowGroups(string root, IReadOnlyList<DuplicateGroup> groups)
    {
        _all = groups.Select(g => new DuplicateGroupViewModel(this, _thumbnails, root, g))
            .OrderByDescending(g => g.ExistingCount > 1).ThenByDescending(g => g.Size).ToList();
        UpdateSummary();
        MarksChanged();
        ApplyFilter();
    }

    private void UpdateSummary()
    {
        var open = _all.Where(g => g.ExistingCount > 1).ToList();
        long wasted = open.Sum(g => (g.ExistingCount - 1) * g.Size);
        Summary = _all.Count == 0
            ? "Keine Duplikate bekannt."
            : $"{_all.Count} Duplikatgruppen  ·  {open.Count} davon mit mehreren vorhandenen Dateien ({open.Sum(g => g.ExistingCount - 1)} überzählig, {PhoneImporter.FormatBytes(wasted)})";
    }

    private void ApplyFilter()
    {
        Groups.Clear();
        foreach (var g in OnlyOpen ? _all.Where(g => g.ExistingCount > 1) : _all)
            Groups.Add(g);
    }

    private void OpenIndex()
    {
        try
        {
            var target = File.Exists(IndexPath) ? $"/select,\"{IndexPath}\"" : $"\"{Root}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true });
        }
        catch { }
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_running is { } t) await Task.WhenAny(t, Task.Delay(TimeSpan.FromSeconds(10)));
    }
}
