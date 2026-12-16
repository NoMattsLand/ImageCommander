using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using ImageCommander.Logic.Albums;
using ImageCommander.Logic.Infrastructure;
using ImageCommander.Logic.Recognition;

namespace ImageCommander.UI.ViewModels;

/// <summary>An entry of the album list: "Alle Bilder" (no album filter) or an album. Its commands serve the
/// album's context menu and the picture context menu.</summary>
public sealed class AlbumItem
{
    internal AlbumItem(long? id, string name, int count, RecognitionViewModel owner)
    {
        Id = id;
        Name = name;
        Count = id == null ? "" : count.ToString("N0");
        IsActiveFunc = () => owner.AlbumId == id;
        ApplyCommand = new RelayCommand(() => owner.ApplyAlbum(this));
        AddCommand = new RelayCommand(() => _ = owner.AddMarkedToAlbumAsync(this));
        RenameCommand = new RelayCommand(() => _ = owner.RenameAlbumAsync(this));
        DeleteCommand = new RelayCommand(() => _ = owner.DeleteAlbumAsync(this));
        SyncCommand = new RelayCommand(() => _ = owner.SyncAlbumsAsync([this]));
        OpenFolderCommand = new RelayCommand(() => owner.OpenAlbumFolder(this));
    }

    private Func<bool> IsActiveFunc { get; }
    public long? Id { get; }
    public string Name { get; }
    public string Label => Id == null ? "Alle Bilder" : Name;
    public string Count { get; }
    public bool IsAlbum => Id != null;
    public bool IsActive => IsActiveFunc();
    public ICommand ApplyCommand { get; }
    public ICommand AddCommand { get; }
    public ICommand RenameCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand SyncCommand { get; }
    public ICommand OpenFolderCommand { get; }
}

/// <summary>Albums in Bilder ansehen: list and filter, adding pictures (drag and drop, context menu), and the album
/// folders under <c>&lt;archive&gt;\Alben</c>.</summary>
public sealed partial class RecognitionViewModel
{
    private long? _albumId;
    private string _albumName = "";
    private List<AlbumInfo> _albumInfos = [];
    private bool _albumsCheckedOnStart;
    private readonly SemaphoreSlim _albumSyncGate = new(1, 1);

    /// <summary>"Alle Bilder" and the albums that still have pictures under the other filters.</summary>
    public ObservableCollection<AlbumItem> Albums { get; } = new();

    /// <summary>The albums only, for "Zu Album hinzufügen".</summary>
    public ObservableCollection<AlbumItem> AlbumTargets { get; } = new();

    public bool HasAlbums => AlbumTargets.Count > 0;

    internal long? AlbumId => _albumId;

    public bool IsAlbumFilterActive => _albumId != null;

    public string RemoveFromAlbumHeader => $"Aus Album „{_albumName}“ entfernen";

    public string SyncAlbumsText => _albumId != null ? "Ordner aktualisieren" : "Alle Ordner aktualisieren";

    private string _albumStatus = "";
    public string AlbumStatus { get => _albumStatus; private set => Set(ref _albumStatus, value); }

    public ICommand NewAlbumCommand { get; private set; } = null!;
    public ICommand NewAlbumFromSelectionCommand { get; private set; } = null!;
    public ICommand RemoveFromAlbumCommand { get; private set; } = null!;
    public ICommand SyncAlbumsCommand { get; private set; } = null!;
    public ICommand OpenAlbumsFolderCommand { get; private set; } = null!;

    private void InitAlbums()
    {
        NewAlbumCommand = new RelayCommand(() => _ = NewAlbumAsync(withMarked: false), () => File.Exists(DatabasePath));
        NewAlbumFromSelectionCommand = new RelayCommand(() => _ = NewAlbumAsync(withMarked: true), () => Selected != null);
        RemoveFromAlbumCommand = new RelayCommand(() => _ = RemoveMarkedFromAlbumAsync(), () => _albumId != null && Selected != null);
        SyncAlbumsCommand = new RelayCommand(
            () => _ = _albumId != null ? SyncAlbumsAsync(AlbumTargets.Where(a => a.Id == _albumId).ToList()) : SyncAllAlbumsAsync(),
            () => HasAlbums);
        OpenAlbumsFolderCommand = new RelayCommand(() =>
        {
            var album = AlbumTargets.FirstOrDefault(a => a.Id == _albumId);
            var folder = album != null ? AlbumFolderSync.FolderPath(_main.DestinationRoot, album.Name) : ArchiveLayout.AlbumsRoot(_main.DestinationRoot);
            OpenFolder(Directory.Exists(folder) ? folder : ArchiveLayout.AlbumsRoot(_main.DestinationRoot));
        });
    }

    private AlbumItem? _selectedAlbum;
    /// <summary>Selected entry of the album list; selecting one shows only the album's pictures.</summary>
    public AlbumItem? SelectedAlbum
    {
        get => _selectedAlbum;
        set
        {
            if (value != null && !value.IsActive) value.ApplyCommand.Execute(null);
            SyncSelection();
        }
    }

    /// <summary>Folders are brought up to date whenever an album changes (saved in settings.json).</summary>
    public bool AutoSyncAlbums
    {
        get => _main.AlbumsAutoSync;
        set
        {
            if (_main.AlbumsAutoSync == value) return;
            _main.AlbumsAutoSync = value;
            OnPropertyChanged();
            if (value) _ = SyncAllAlbumsAsync();
        }
    }

    /// <summary>Shows only the album's pictures. Album and year are alternatives: choosing an album drops the dates.</summary>
    internal void ApplyAlbum(AlbumItem item)
    {
        _albumId = item.Id;
        _albumName = item.Name;
        if (item.Id != null && (_from != null || _to != null))
        {
            _from = _to = null;
            OnPropertyChanged(nameof(From)); OnPropertyChanged(nameof(To));
        }
        SyncSelection();
        _ = SearchAsync();
    }

    /// <summary>Keeps the albums for "Zu Album hinzufügen" and the album list (built with the filter counts).</summary>
    private void FillAlbums(List<AlbumInfo> albums)
    {
        _albumInfos = albums;
        AlbumTargets.Clear();
        foreach (var a in albums) AlbumTargets.Add(new AlbumItem(a.Id, a.Name, a.Pictures, this));
        if (_albumId is { } current && albums.FirstOrDefault(a => a.Id == current) is { } still) _albumName = still.Name;
        else _albumId = null; // deleted
        OnPropertyChanged(nameof(HasAlbums));
    }

    private async Task RefreshAlbumsAsync()
    {
        var db = DatabasePath;
        try
        {
            var albums = await Task.Run(() => new PhotoIndex(db).Albums());
            FillAlbums(albums);
            await UpdateFacetsAsync();
        }
        catch (Exception ex)
        {
            AlbumStatus = $"Alben können nicht gelesen werden: {ex.Message}";
        }
    }

    // ---- creating, renaming, deleting -------------------------------------------------------

    /// <summary>Asks for a name; null if cancelled or the name cannot be used (a message was shown).</summary>
    private string? AskAlbumName(string title, string initial, long? renaming)
    {
        var name = TextPrompt.Show(title, "Name des Albums:", initial)?.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        if (AlbumNameProblem(name, renaming) is { } problem)
        {
            MessageBox.Show(problem, "ImageCommander", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        return name;
    }

    /// <summary>Why the name cannot be used, or null. Two albums must not share a folder (e.g. "a/b" and "a_b");
    /// the name of an existing album is fine (pictures are added to it).</summary>
    internal string? AlbumNameProblem(string name, long? renaming = null)
    {
        name = name.Trim();
        if (name.Length == 0) return "Der Name des Albums ist leer.";
        var folder = AlbumFolderSync.FolderName(name);
        var clash = AlbumTargets.FirstOrDefault(a => a.Id != renaming
            && !a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
            && AlbumFolderSync.FolderName(a.Name).Equals(folder, StringComparison.OrdinalIgnoreCase));
        return clash == null ? null : $"Das Album „{clash.Name}“ hätte denselben Ordner „{folder}“. Bitte einen anderen Namen wählen.";
    }

    /// <summary>Puts the pictures of an imported folder into an album (created if there is none of this name yet).
    /// Returns what happened, for the import's status line.</summary>
    internal async Task<string> AddImportedToAlbumAsync(string name, IReadOnlyList<string> paths)
    {
        name = name.Trim();
        var db = DatabasePath;
        var (id, added) = await Task.Run(() =>
        {
            var index = new PhotoIndex(db);
            var albumId = index.CreateAlbum(name);
            return (albumId, index.AddToAlbum(albumId, paths));
        });
        var text = $"Album „{name}“: {added:N0} Bild{(added == 1 ? "" : "er")} hinzugefügt";
        AlbumStatus = text + ".";
        _main.Log($"Alben: {text}.");
        await RefreshAlbumsAsync();
        if (_albumId == id) await SearchAsync();
        if (AutoSyncAlbums && added > 0) await SyncAlbumsAsync(AlbumTargets.Where(a => a.Id == id).ToList());
        return text;
    }

    private async Task NewAlbumAsync(bool withMarked)
    {
        var paths = withMarked ? MarkedHits().Select(h => h.RelativePath).ToList() : [];
        var name = AskAlbumName(withMarked ? $"Neues Album mit {paths.Count} Bild{(paths.Count == 1 ? "" : "ern")}" : "Neues Album", "", null);
        if (name == null) return;
        var db = DatabasePath;
        try
        {
            var id = await Task.Run(() =>
            {
                var index = new PhotoIndex(db);
                var albumId = index.CreateAlbum(name);
                if (paths.Count > 0) index.AddToAlbum(albumId, paths);
                return albumId;
            });
            AlbumStatus = paths.Count > 0 ? $"Album „{name}“ mit {paths.Count:N0} Bildern angelegt." : $"Album „{name}“ angelegt. Bilder hierher ziehen oder per Rechtsklick hinzufügen.";
            _main.Log($"Alben: {AlbumStatus}");
            await RefreshAlbumsAsync();
            if (AutoSyncAlbums) await SyncAlbumsAsync(AlbumTargets.Where(a => a.Id == id).ToList());
        }
        catch (Exception ex)
        {
            AlbumStatus = $"Album konnte nicht angelegt werden: {ex.Message}";
        }
    }

    internal async Task RenameAlbumAsync(AlbumItem album)
    {
        if (album.Id is not { } id) return;
        var name = AskAlbumName("Album umbenennen", album.Name, id);
        if (name == null || name == album.Name) return;
        var db = DatabasePath;
        var root = _main.DestinationRoot;
        try
        {
            if (!await Task.Run(() => new PhotoIndex(db).RenameAlbum(id, name)))
            {
                MessageBox.Show($"Es gibt schon ein Album „{name}“.", "ImageCommander", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            // the folder follows the name
            var oldFolder = AlbumFolderSync.FolderPath(root, album.Name);
            var newFolder = AlbumFolderSync.FolderPath(root, name);
            if (Directory.Exists(oldFolder) && !string.Equals(oldFolder, newFolder, StringComparison.Ordinal))
            {
                if (string.Equals(oldFolder, newFolder, StringComparison.OrdinalIgnoreCase))
                {
                    var tmp = oldFolder + ".renaming";
                    Directory.Move(oldFolder, tmp); // only the case changes: Windows needs a detour
                    Directory.Move(tmp, newFolder);
                }
                else if (!Directory.Exists(newFolder)) Directory.Move(oldFolder, newFolder);
            }
            if (_albumId == id) _albumName = name;
            AlbumStatus = $"Album „{album.Name}“ heißt jetzt „{name}“.";
            _main.Log($"Alben: {AlbumStatus}");
            await RefreshAlbumsAsync();
            if (AutoSyncAlbums) await SyncAlbumsAsync(AlbumTargets.Where(a => a.Id == id).ToList());
        }
        catch (Exception ex)
        {
            AlbumStatus = $"Umbenennen fehlgeschlagen: {ex.Message}";
        }
    }

    internal async Task DeleteAlbumAsync(AlbumItem album)
    {
        if (album.Id is not { } id) return;
        if (MessageBox.Show($"Album „{album.Name}“ löschen? Die Bilder selbst bleiben im Archiv.", "ImageCommander",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        var folder = AlbumFolderSync.FolderPath(_main.DestinationRoot, album.Name);
        bool deleteFolder = Directory.Exists(folder) && MessageBox.Show(
            $"Den Ordner\n{folder}\nmit den Kopien auch in den Papierkorb verschieben?", "ImageCommander",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        var db = DatabasePath;
        try
        {
            await Task.Run(() =>
            {
                new PhotoIndex(db).DeleteAlbum(id);
                if (deleteFolder) RecycleBin.Delete(folder);
            });
            AlbumStatus = $"Album „{album.Name}“ gelöscht{(deleteFolder ? ", Ordner im Papierkorb" : "")}.";
            _main.Log($"Alben: {AlbumStatus}");
        }
        catch (Exception ex)
        {
            AlbumStatus = $"Löschen fehlgeschlagen: {ex.Message}";
        }
        bool wasShown = _albumId == id;
        await RefreshAlbumsAsync();
        if (wasShown) await SearchAsync();
    }

    // ---- members ----------------------------------------------------------------------------

    internal Task AddMarkedToAlbumAsync(AlbumItem album) =>
        AddToAlbumAsync(album, MarkedHits().Select(h => h.RelativePath).ToList());

    /// <summary>Adds pictures to an album (from the context menu or dropped onto it).</summary>
    public async Task AddToAlbumAsync(AlbumItem album, IReadOnlyList<string> paths)
    {
        if (album.Id is not { } id || paths.Count == 0) return;
        var db = DatabasePath;
        try
        {
            int added = await Task.Run(() => new PhotoIndex(db).AddToAlbum(id, paths));
            AlbumStatus = added == paths.Count ? $"{added:N0} Bild{(added == 1 ? "" : "er")} zu „{album.Name}“ hinzugefügt."
                : $"{added:N0} von {paths.Count:N0} Bildern zu „{album.Name}“ hinzugefügt, die anderen waren schon drin.";
            await RefreshAlbumsAsync();
            if (_albumId == id) await SearchAsync();
            if (AutoSyncAlbums && added > 0) await SyncAlbumsAsync(AlbumTargets.Where(a => a.Id == id).ToList());
        }
        catch (Exception ex)
        {
            AlbumStatus = $"Hinzufügen fehlgeschlagen: {ex.Message}";
        }
    }

    private async Task RemoveMarkedFromAlbumAsync()
    {
        if (_albumId is not { } id) return;
        var paths = MarkedHits().Select(h => h.RelativePath).ToList();
        if (paths.Count == 0) return;
        var name = _albumName;
        var db = DatabasePath;
        try
        {
            int removed = await Task.Run(() => new PhotoIndex(db).RemoveFromAlbum(id, paths));
            AlbumStatus = $"{removed:N0} Bild{(removed == 1 ? "" : "er")} aus „{name}“ entfernt (im Archiv bleiben sie).";
            await RefreshAlbumsAsync();
            await SearchAsync();
            if (AutoSyncAlbums && removed > 0) await SyncAlbumsAsync(AlbumTargets.Where(a => a.Id == id).ToList());
        }
        catch (Exception ex)
        {
            AlbumStatus = $"Entfernen fehlgeschlagen: {ex.Message}";
        }
    }

    // ---- folders ----------------------------------------------------------------------------

    private Task SyncAllAlbumsAsync() => SyncAlbumsAsync(AlbumTargets.ToList());

    /// <summary>Creates or updates the folders of these albums. Files in a folder that do not belong to its album
    /// are only removed (to the recycle bin) after the user agreed.</summary>
    internal async Task SyncAlbumsAsync(IReadOnlyList<AlbumItem> albums)
    {
        if (albums.Count == 0) return;
        var db = DatabasePath;
        var root = _main.DestinationRoot;
        await _albumSyncGate.WaitAsync();
        try
        {
            var summary = new List<string>();
            foreach (var album in albums)
            {
                if (album.Id is not { } id) continue;
                AlbumStatus = $"Aktualisiere Ordner „{album.Name}“…";
                var plan = await Task.Run(() => AlbumFolderSync.Plan(root, album.Name, new PhotoIndex(db).AlbumEntries(id)));
                bool remove = plan.Extra.Count > 0 && ConfirmRemoval(album.Name, plan);
                var result = await Task.Run(() => AlbumFolderSync.Apply(plan, remove));

                var parts = new List<string>();
                if (result.Copied > 0) parts.Add($"{result.Copied:N0} kopiert");
                if (result.Removed > 0) parts.Add($"{result.Removed:N0} in den Papierkorb");
                if (plan.Extra.Count > 0 && !remove) parts.Add($"{plan.Extra.Count:N0} fremde Dateien behalten");
                if (plan.Missing.Count > 0) parts.Add($"{plan.Missing.Count:N0} nicht mehr im Archiv");
                if (result.Failed > 0) parts.Add($"{result.Failed:N0} Fehler");
                var text = $"„{album.Name}“: " + (parts.Count > 0 ? string.Join(", ", parts) : "aktuell");
                summary.Add(text);
                if (parts.Count > 0) _main.Log($"Alben: Ordner {text}.");
                foreach (var error in result.Errors) _main.Log($"Alben: {error}");
            }
            AlbumStatus = albums.Count == 1 ? $"Ordner {summary.FirstOrDefault()}."
                : $"{albums.Count} Ordner aktualisiert. " + string.Join("; ", summary.Where(s => !s.EndsWith("aktuell")));
        }
        catch (Exception ex)
        {
            AlbumStatus = $"Ordner konnte nicht aktualisiert werden: {ex.Message}";
            _main.Log($"Alben: {AlbumStatus}");
        }
        finally
        {
            _albumSyncGate.Release();
        }
    }

    private static bool ConfirmRemoval(string albumName, AlbumSyncPlan plan)
    {
        const int shown = 15;
        var names = string.Join("\n", plan.Extra.Take(shown).Select(f => "   " + Path.GetFileName(f)));
        if (plan.Extra.Count > shown) names += $"\n   … und {plan.Extra.Count - shown:N0} weitere";
        var answer = MessageBox.Show(
            $"Im Ordner\n{plan.Folder}\nliegen {plan.Extra.Count:N0} Dateien, die nicht (mehr) zum Album „{albumName}“ gehören:\n\n{names}\n\n" +
            "In den Papierkorb verschieben?\n(Nein: Sie bleiben liegen, der Rest wird trotzdem aktualisiert.)",
            "ImageCommander – Album-Ordner", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return answer == MessageBoxResult.Yes;
    }

    internal void OpenAlbumFolder(AlbumItem album)
    {
        var folder = AlbumFolderSync.FolderPath(_main.DestinationRoot, album.Name);
        if (!Directory.Exists(folder))
        {
            AlbumStatus = $"Der Ordner von „{album.Name}“ existiert noch nicht: \"{SyncAlbumsText}\" legt ihn an.";
            return;
        }
        OpenFolder(folder);
    }

    private void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { _main.Log($"Kann {folder} nicht öffnen: {ex.Message}"); }
    }
}
