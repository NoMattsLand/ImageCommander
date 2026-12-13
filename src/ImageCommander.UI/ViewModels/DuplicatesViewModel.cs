using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Import;

namespace ImageCommander.UI.ViewModels;

public sealed class DuplicateFileViewModel(string root, string relativePath)
{
    public string RelativePath { get; } = relativePath;
    public string FullPath { get; } = Path.Combine(root, relativePath);
    public bool Exists { get; } = File.Exists(Path.Combine(root, relativePath));
    public string State => Exists ? "vorhanden" : "gelöscht";

    public ICommand ShowCommand => new RelayCommand(() =>
    {
        var target = Exists ? $"/select,\"{FullPath}\"" : $"\"{Path.GetDirectoryName(FullPath)}\"";
        try { Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true }); } catch { }
    });
}

public sealed class DuplicateGroupViewModel
{
    public DuplicateGroupViewModel(string root, DuplicateGroup group)
    {
        Crc = group.Crc;
        Size = group.Size;
        Files = group.Files.Select(f => new DuplicateFileViewModel(root, f)).ToList();
        ExistingCount = Files.Count(f => f.Exists);
    }

    public string Crc { get; }
    public long Size { get; }
    public IReadOnlyList<DuplicateFileViewModel> Files { get; }
    public int ExistingCount { get; }
    public string Header => $"CRC {Crc}  ·  {PhoneImporter.FormatBytes(Size)}  ·  {Files.Count} Namen, {ExistingCount} vorhanden";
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
    }

    public ObservableCollection<DuplicateGroupViewModel> Groups { get; } = new();

    public ICommand ScanCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand OpenIndexCommand { get; }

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
        _all = groups.Select(g => new DuplicateGroupViewModel(root, g))
            .OrderByDescending(g => g.ExistingCount > 1).ThenByDescending(g => g.Size).ToList();

        var open = _all.Where(g => g.ExistingCount > 1).ToList();
        long wasted = open.Sum(g => (g.ExistingCount - 1) * g.Size);
        Summary = _all.Count == 0
            ? "Keine Duplikate bekannt."
            : $"{_all.Count} Duplikatgruppen  ·  {open.Count} davon mit mehreren vorhandenen Dateien ({open.Sum(g => g.ExistingCount - 1)} überzählig, {PhoneImporter.FormatBytes(wasted)})";
        ApplyFilter();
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
