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
        DeleteMarkedCommand = new RelayCommand(() => _ = _owner.DeleteMarkedAsync([this]), () => MarkedCount > 0 && !_owner.IsBusy);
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

    /// <summary>Marks every existing file but one for deleting. Files the user already marked stay marked;
    /// the kept one is chosen among the unmarked ones: no copy suffix, then the shortest path.</summary>
    internal void MarkAllButOne()
    {
        var keep = Files.Where(f => f.Exists && !f.MarkedForDelete)
            .OrderBy(f => LooksLikeCopy(f.FileName))
            .ThenBy(f => f.RelativePath.Length)
            .ThenBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (keep == null) return;
        foreach (var f in Files)
            if (f != keep && f.Exists) f.MarkedForDelete = true;
    }

    private static bool LooksLikeCopy(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        return name.Contains("kopie", StringComparison.OrdinalIgnoreCase)
            || name.Contains("copy", StringComparison.OrdinalIgnoreCase)
            || System.Text.RegularExpressions.Regex.IsMatch(name, @"\(\d+\)$");
    }

    internal void MarksChanged()
    {
        OnPropertyChanged(nameof(MarkedCount));
        OnPropertyChanged(nameof(DeleteLabel));
        if (_owner.BatchingMarks) return; // the owner refreshes once at the end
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
        ScanCommand = new RelayCommand(() => _running = ScanAsync(recheckAll: false), () => !IsBusy);
        RecheckAllCommand = new RelayCommand(() => _running = ScanAsync(recheckAll: true), () => !IsBusy);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        OpenIndexCommand = new RelayCommand(OpenIndex);
        DeleteAllMarkedCommand = new RelayCommand(() => _ = DeleteMarkedAsync(_all), () => MarkedCount > 0 && !IsBusy);
        DeleteAllButOneCommand = new RelayCommand(() => _ = DeleteAllButOneAsync(), () => !IsBusy && _all.Any(g => g.ExistingCount > 1));
        _thumbnails = new ThumbnailLoader(dispatcher);
    }

    private readonly ThumbnailLoader _thumbnails;

    public ObservableCollection<DuplicateGroupViewModel> Groups { get; } = new();

    public ICommand ScanCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand OpenIndexCommand { get; }
    public ICommand DeleteAllMarkedCommand { get; }
    public ICommand DeleteAllButOneCommand { get; }

    /// <summary>Marks all but one existing file of every group, then deletes after asking.
    /// If the user cancels, the marks stay so they can be checked and changed.</summary>
    private Task DeleteAllButOneAsync()
    {
        BatchingMarks = true;
        try
        {
            foreach (var g in _all.Where(g => g.ExistingCount > 1))
                g.MarkAllButOne();
        }
        finally
        {
            BatchingMarks = false;
            MarksChanged();
            CommandManager.InvalidateRequerySuggested();
        }
        return DeleteMarkedAsync(_all);
    }

    /// <summary>While true, groups do not tell the owner about each single mark (that made marking thousands slow).</summary>
    internal bool BatchingMarks { get; private set; }

    public int MarkedCount => _all.Sum(g => g.MarkedCount);
    public string DeleteAllLabel => MarkedCount > 0 ? $"Alle markierten löschen ({MarkedCount})" : "Alle markierten löschen";

    internal void MarksChanged()
    {
        OnPropertyChanged(nameof(MarkedCount));
        OnPropertyChanged(nameof(DeleteAllLabel));
    }

    /// <summary>Moves the marked files of <paramref name="groups"/> to the recycle bin, after asking.
    /// Each group keeps at least one file: marking refuses the last one, and this checks again.
    /// The files are moved on a background thread; the window stays usable and shows the progress.</summary>
    internal async Task DeleteMarkedAsync(IEnumerable<DuplicateGroupViewModel> groups)
    {
        if (IsBusy) return;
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

        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsDeleting = true;
        Progress = 0;
        Status = "Verschiebe Dateien in den Papierkorb…";
        var paths = plan.SelectMany(x => x.Files).Select(f => (f.FullPath, f.RelativePath)).ToList();
        int deleted = 0, failed = 0;
        try
        {
            (deleted, failed) = await RunOnStaThread(() => DeleteFiles(paths, cts.Token));
        }
        catch (Exception ex)
        {
            _main.Log($"Duplikate: Fehler beim Löschen: {ex.Message}");
        }
        finally
        {
            // refresh the groups once, on the UI thread
            BatchingMarks = true;
            try
            {
                foreach (var (g, files) in plan)
                {
                    foreach (var f in files) f.Exists = File.Exists(f.FullPath);
                    g.FilesChanged();
                }
            }
            finally { BatchingMarks = false; }
            MarksChanged();
            UpdateSummary();
            ApplyFilter(); // groups with a single file left disappear
            IsDeleting = false;
            ProgressText = "";
            _cts = null;
        }

        int skipped = count - deleted - failed;
        Status = $"{deleted} Datei(en) in den Papierkorb verschoben"
            + (failed > 0 ? $", {failed} nicht gelöscht (siehe Log)" : "")
            + (skipped > 0 ? $", {skipped} wegen Abbruch nicht bearbeitet" : "") + ".";
        _main.Log($"Duplikate: {Status}");
    }

    /// <summary>Runs on the background thread: moves each file to the recycle bin and reports the progress.</summary>
    private (int Deleted, int Failed) DeleteFiles(IReadOnlyList<(string FullPath, string RelativePath)> files, CancellationToken ct)
    {
        int deleted = 0, failed = 0;
        long lastReport = 0;
        for (int i = 0; i < files.Count; i++)
        {
            if (ct.IsCancellationRequested) break;
            var (full, relative) = files[i];
            try
            {
                RecycleBin.Delete(full);
                deleted++;
                _main.Log($"Duplikate: in den Papierkorb: {relative}");
            }
            catch (Exception ex)
            {
                failed++;
                _main.Log($"Duplikate: {relative} konnte nicht gelöscht werden: {ex.Message}");
            }

            long now = Environment.TickCount64;
            if (now - lastReport >= 100 || i == files.Count - 1)
            {
                lastReport = now;
                int done = i + 1, total = files.Count;
                _dispatcher.BeginInvoke(() =>
                {
                    if (!IsDeleting) return;
                    Progress = 100.0 * done / total;
                    ProgressText = $"{done:N0} von {total:N0} Dateien";
                    Status = $"In den Papierkorb: {relative}";
                });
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
        }) { IsBackground = true, Name = "Duplikate löschen" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    public string Root => _main.DestinationRoot;
    /// <summary>Folder the scan looks in (shown in the tab).</summary>
    public string ScanFolder => ImageCommander.Logic.Infrastructure.ArchiveLayout.PhotosRoot(Root);
    public string IndexPath => Path.Combine(Root, ImageCommander.Logic.Recognition.PhotoIndex.FileName);

    private bool _isScanning;
    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (!Set(ref _isScanning, value)) return;
            OnPropertyChanged(nameof(IsBusy));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private bool _isDeleting;
    public bool IsDeleting
    {
        get => _isDeleting;
        private set
        {
            if (!Set(ref _isDeleting, value)) return;
            OnPropertyChanged(nameof(IsBusy));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>Scanning or deleting: the progress shows and the other actions wait.</summary>
    public bool IsBusy => IsScanning || IsDeleting;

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
        OnPropertyChanged(nameof(ScanFolder));
        OnPropertyChanged(nameof(IndexPath));
        if (IsBusy) return; // the scan or deletion shows its result when done
        var root = Root;
        try
        {
            var (groups, count) = await Task.Run(() =>
            {
                var index = CrcIndex.For(root);
                return (index.Groups, index.Count);
            });
            ShowGroups(root, groups);
            if (count > 0 && !IsBusy)
                Status = $"{count} CRCs im Cache. \"Duplikate suchen\" prüft neue und geänderte Dateien.";
        }
        catch (Exception ex)
        {
            Status = $"CRC-Datei kann nicht gelesen werden: {ex.Message}";
        }
    }

    /// <summary>Like the search, but computes every CRC again instead of using the cached ones.</summary>
    public ICommand RecheckAllCommand { get; }

    private async Task ScanAsync(bool recheckAll)
    {
        if (IsBusy) return;
        var root = Root;
        var includeVideos = _main.IncludeVideos;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsScanning = true;
        Progress = 0;
        Status = "Suche Dateien…";
        _main.Log(recheckAll ? $"Duplikatsuche (alle CRCs neu) gestartet in {root}" : $"Duplikatsuche gestartet in {root}");

        try
        {
            var result = await Task.Run(() => DuplicateScanner.Scan(
                CrcIndex.For(root), includeVideos,
                progress: p => _dispatcher.BeginInvoke(() => ShowProgress(p)),
                log: m => _main.Log($"Duplikate: {m}"),
                ct: cts.Token,
                recheckAll: recheckAll));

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
        Summary = open.Count == 0
            ? "Keine Duplikate vorhanden."
            : $"{open.Count} Duplikatgruppen  ·  {open.Sum(g => g.ExistingCount - 1)} überzählige Dateien ({PhoneImporter.FormatBytes(wasted)})";
    }

    private void ApplyFilter()
    {
        Groups.Clear();
        foreach (var g in _all.Where(g => g.ExistingCount > 1))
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
