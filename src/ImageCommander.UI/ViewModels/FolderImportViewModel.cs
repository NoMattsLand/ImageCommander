using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Import;
using Microsoft.Win32;

namespace ImageCommander.UI.ViewModels;

/// <summary>A folder chosen in "Import Images": optionally becomes an album, named after the folder unless changed.</summary>
public sealed class ImportFolderItem : ObservableObject
{
    internal ImportFolderItem(string path, FolderImportViewModel owner)
    {
        Path = path;
        _albumName = new DirectoryInfo(path).Name.TrimEnd(':', '\\');
        RemoveCommand = new RelayCommand(() => owner.Remove(this), () => !owner.IsBusy);
    }

    public string Path { get; }

    private bool _asAlbum;
    public bool AsAlbum { get => _asAlbum; set => Set(ref _asAlbum, value); }

    private string _albumName;
    public string AlbumName { get => _albumName; set => Set(ref _albumName, value); }

    private string _status = "Bereit";
    public string Status { get => _status; private set => Set(ref _status, value); }

    private StatusKind _statusKind = StatusKind.Idle;
    public StatusKind StatusKind { get => _statusKind; private set => Set(ref _statusKind, value); }

    internal void SetStatus(StatusKind kind, string text)
    {
        StatusKind = kind;
        Status = text;
    }

    public ICommand RemoveCommand { get; }
}

/// <summary>"Import Images": copies the pictures of folders on the PC into the archive (year folders, like the phone
/// sync) and, if wanted, makes an album of each folder.</summary>
public sealed class FolderImportViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly Dispatcher _dispatcher;
    private readonly FolderImporter _importer = new();
    private CancellationTokenSource? _cts;
    private Task? _running;

    public ObservableCollection<ImportFolderItem> Folders { get; } = new();

    public ICommand AddFolderCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand CancelCommand { get; }

    public FolderImportViewModel(MainViewModel main, Dispatcher dispatcher)
    {
        _main = main;
        _dispatcher = dispatcher;
        AddFolderCommand = new RelayCommand(AddFolders, () => !IsBusy);
        ImportCommand = new RelayCommand(() => _running = ImportAsync(), () => !IsBusy && Folders.Count > 0);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        Folders.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoFolders));
    }

    public bool HasNoFolders => Folders.Count == 0;

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }

    private double _progress;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }

    private bool _isIndeterminate;
    public bool IsIndeterminate { get => _isIndeterminate; private set => Set(ref _isIndeterminate, value); }

    private string _progressText = "";
    public string ProgressText { get => _progressText; private set => Set(ref _progressText, value); }

    private string _status = "";
    public string Status { get => _status; private set => Set(ref _status, value); }

    // ---- choosing folders -------------------------------------------------------------------

    private void AddFolders()
    {
        var dialog = new OpenFolderDialog { Title = "Ordner mit Bildern wählen", Multiselect = true };
        if (dialog.ShowDialog() != true) return;

        var refused = new List<string>();
        foreach (var folder in dialog.FolderNames)
        {
            if (FolderImporter.CheckSource(folder, _main.DestinationRoot) is { } problem) { refused.Add(problem); continue; }
            if (Folders.Any(f => string.Equals(Path.GetFullPath(f.Path), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase))) continue;
            Folders.Add(new ImportFolderItem(folder, this));
        }
        Status = string.Join(" ", refused);
    }

    internal void Remove(ImportFolderItem item)
    {
        if (!IsBusy) Folders.Remove(item);
    }

    // ---- import -----------------------------------------------------------------------------

    private async Task ImportAsync()
    {
        var root = _main.DestinationRoot;
        var folders = Folders.ToList();

        // check everything before copying anything: a name that cannot be used is easier to fix now
        foreach (var item in folders)
        {
            var problem = FolderImporter.CheckSource(item.Path, root)
                ?? (item.AsAlbum ? _main.Recognition.AlbumNameProblem(item.AlbumName) : null);
            if (problem != null)
            {
                item.SetStatus(StatusKind.Error, problem);
                Status = "Bitte zuerst die markierten Ordner korrigieren oder entfernen.";
                return;
            }
        }

        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        Status = "";
        int copiedTotal = 0;
        CrcIndex? index = null;
        try { index = CrcIndex.For(root); }
        catch (Exception ex) { _main.Log($"Import: CRC-Index nicht verfügbar, doppelte Bilder werden nur am Namen erkannt: {ex.Message}"); }

        try
        {
            foreach (var item in folders)
            {
                if (cts.IsCancellationRequested) { item.SetStatus(StatusKind.Warning, "Abgebrochen"); continue; }

                item.SetStatus(StatusKind.Working, "Wird importiert…");
                IsIndeterminate = true;
                Progress = 0;
                ProgressText = $"Durchsuche {item.Path}…";
                _main.Log($"Import: {item.Path} -> {root}");

                var options = new FolderImportOptions
                {
                    SourceFolder = item.Path,
                    DestinationRoot = root,
                    IncludeVideos = _main.IncludeVideos,
                    CrcIndex = index,
                };
                var result = await Task.Run(() => _importer.Run(options,
                    progress: p => _dispatcher.BeginInvoke(() => ShowProgress(item, p)),
                    log: m => _main.Log($"Import: {m}"),
                    cts.Token));
                copiedTotal += result.FilesCopied;

                string? albumText = null;
                if (item.AsAlbum && result.ArchivePaths.Count > 0)
                {
                    try { albumText = await _main.Recognition.AddImportedToAlbumAsync(item.AlbumName, result.ArchivePaths); }
                    catch (Exception ex)
                    {
                        albumText = $"Album konnte nicht gefüllt werden: {ex.Message}";
                        _main.Log($"Import: {albumText}");
                    }
                }
                ShowResult(item, result, albumText);
            }
        }
        finally
        {
            IsBusy = false;
            IsIndeterminate = false;
            ProgressText = "";
            _cts = null;
            CommandManager.InvalidateRequerySuggested();
        }

        _ = _main.Duplicates.LoadAsync();
        if (copiedTotal > 0) await _main.UpdateIndexAfterImportAsync();
    }

    private void ShowProgress(ImportFolderItem item, ImportProgress p)
    {
        if (p.Phase == ImportPhase.Scanning) return;
        IsIndeterminate = false;
        Progress = p.BytesTotal > 0 ? 100.0 * p.BytesCopied / p.BytesTotal : p.FilesTotal > 0 ? 100.0 * p.FilesProcessed / p.FilesTotal : 0;
        ProgressText = $"{System.IO.Path.GetFileName(item.Path)}: {p.FilesProcessed:N0} von {p.FilesTotal:N0} Dateien, " +
                       $"{p.FilesCopied:N0} kopiert, {p.FilesAlreadyPresent:N0} schon im Archiv" +
                       (p.CurrentFile != null ? $" · {p.CurrentFile}" : "");
    }

    private void ShowResult(ImportFolderItem item, FolderImportResult r, string? albumText)
    {
        var counts = r.FilesFound == 0 ? "Keine Bilder gefunden"
            : $"{r.FilesCopied:N0} kopiert ({PhoneImporter.FormatBytes(r.BytesCopied)}), {r.FilesAlreadyPresent:N0} waren schon im Archiv";
        var parts = new[] { counts, r.Error, albumText }.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!.TrimEnd('.'));
        var text = string.Join(". ", parts) + ".";
        var kind = r.Outcome switch
        {
            ImportOutcome.Completed => StatusKind.Success,
            ImportOutcome.DestinationError => StatusKind.Error,
            _ => StatusKind.Warning,
        };
        if (r.Outcome == ImportOutcome.Cancelled) text = "Abgebrochen. " + text;
        item.SetStatus(kind, text);
        _main.Log($"Import: {item.Path}: {text}");
    }

    /// <summary>Cancels a running import and waits for it to remove its temporary file.</summary>
    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_running != null) await Task.WhenAny(_running, Task.Delay(TimeSpan.FromSeconds(15)));
    }
}
