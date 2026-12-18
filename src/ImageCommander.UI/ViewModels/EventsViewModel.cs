using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Events;

namespace ImageCommander.UI.ViewModels;

/// <summary>A picture on an event card.</summary>
public sealed class EventCoverViewModel(string fullPath, ThumbnailLoader thumbnails) : ObservableObject
{
    public string FullPath { get; } = fullPath;
    public ImageSource? Thumbnail => thumbnails.Get(FullPath, 192, () => OnPropertyChanged(nameof(Thumbnail)));
    public ICommand OpenCommand { get; } = new RelayCommand(() =>
    {
        try { Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true }); } catch { }
    });
}

public sealed class EventViewModel : ObservableObject
{
    public EventViewModel(PhotoEvent e, string root, ThumbnailLoader thumbnails, EventsViewModel owner)
    {
        Event = e;
        Covers = e.Covers(6).Select(c => new EventCoverViewModel(Path.Combine(root, c.RelativePath), thumbnails)).ToList();
        ShowCommand = new RelayCommand(() => owner.Show(this));
        SaveCommand = new RelayCommand(() => _ = owner.SaveAsync(this), () => !IsSaved);
        RenameCommand = new RelayCommand(() => _ = owner.RenameAsync(this), () => IsSaved);
        FolderCommand = new RelayCommand(() => _ = owner.FolderAsync(this), () => IsSaved);
        ShowAlbumCommand = new RelayCommand(() => owner.ShowAlbum(this), () => IsSaved);
    }

    public ICommand SaveCommand { get; }
    public ICommand RenameCommand { get; }
    public ICommand FolderCommand { get; }
    public ICommand ShowAlbumCommand { get; }

    private long? _albumId;
    /// <summary>The album the event was saved as (Ereignisse → Speichern), if any.</summary>
    public long? AlbumId => _albumId;
    private string? _savedName;
    public string? SavedName => _savedName;
    public bool IsSaved => _albumId != null;
    public bool IsNotSaved => !IsSaved;
    public string SavedText => _savedName == null ? "" : $"Gespeichert als „{_savedName}“";

    internal void SetSaved(long? albumId, string? name)
    {
        _albumId = albumId;
        _savedName = name;
        OnPropertyChanged(nameof(AlbumId)); OnPropertyChanged(nameof(SavedName)); OnPropertyChanged(nameof(IsSaved));
        OnPropertyChanged(nameof(IsNotSaved)); OnPropertyChanged(nameof(SavedText));
        CommandManager.InvalidateRequerySuggested();
    }

    public PhotoEvent Event { get; }
    public bool IsTrip => Event.Kind == EventKind.Trip;
    public string Title => Event.Title;
    public string Glyph => IsTrip ? "" : ""; // airplane, calendar
    public IReadOnlyList<EventCoverViewModel> Covers { get; }
    public ICommand ShowCommand { get; }

    public string DateText
    {
        get
        {
            var de = CultureInfo.GetCultureInfo("de-DE");
            var (s, e) = (Event.Start, Event.End);
            var dates = s.Date == e.Date
                ? s.ToString("ddd, dd.MM.yyyy", de) + (s.TimeOfDay != TimeSpan.Zero ? $"  {s:HH:mm}–{e:HH:mm}" : "")
                : $"{s.ToString("ddd, dd.MM.", de)} – {e.ToString("ddd, dd.MM.yyyy", de)}  ({(e.Date - s.Date).Days + 1} Tage)";
            return $"{dates}  ·  {Event.Pictures.Count:N0} Bilder";
        }
    }

    /// <summary>Date and place, the suggestion for the name.</summary>
    public string SuggestedName => EventFinder.SuggestName(Event);
}

/// <summary>"Ereignisse": trips (pictures away from home) and occasions (many pictures within a few hours), found in
/// the time and place of the pictures. Each can be shown in Bilder ansehen or saved as an album.</summary>
public sealed class EventsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly ThumbnailLoader _thumbnails;
    private List<EventViewModel> _all = [];

    public EventsViewModel(MainViewModel main, Dispatcher dispatcher)
    {
        _main = main;
        _thumbnails = new ThumbnailLoader(dispatcher);
        FindCommand = new RelayCommand(() => _ = FindAsync(), () => !IsBusy);
    }

    public ObservableCollection<EventViewModel> Events { get; } = new();
    public ObservableCollection<string> YearLabels { get; } = new();
    public ICommand FindCommand { get; }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set { if (Set(ref _isBusy, value)) CommandManager.InvalidateRequerySuggested(); } }

    private string _status = "„Ereignisse suchen“ findet Reisen (Bilder fern von zu Hause) und Anlässe (viele Bilder in wenigen Stunden).";
    public string Status { get => _status; private set => Set(ref _status, value); }

    private string _summary = "";
    public string Summary { get => _summary; private set => Set(ref _summary, value); }

    private int _yearIndex;
    public int YearIndex { get => _yearIndex; set { if (Set(ref _yearIndex, Math.Max(0, value))) Filter(); } }

    private int _kindIndex;
    /// <summary>0 all, 1 trips, 2 occasions.</summary>
    public int KindIndex { get => _kindIndex; set { if (Set(ref _kindIndex, Math.Clamp(value, 0, 2))) Filter(); } }

    private string DatabasePath => Path.Combine(_main.DestinationRoot, PhotoIndex.FileName);

    public void Reset()
    {
        _all = [];
        Events.Clear();
        YearLabels.Clear();
        Summary = "";
    }

    private async Task FindAsync()
    {
        var db = DatabasePath;
        if (!File.Exists(db))
        {
            Status = "Das Archiv ist noch nicht analysiert (Analyse → Zeit, Ort und Bewertung).";
            return;
        }
        IsBusy = true;
        Status = "Suche Ereignisse…";
        try
        {
            var root = _main.DestinationRoot;
            var (events, saved) = await Task.Run(() =>
            {
                var index = new PhotoIndex(db);
                return (EventFinder.Find(index.TimelineItems()), index.SavedEvents());
            });
            _all = events.Select(e => new EventViewModel(e, root, _thumbnails, this)).ToList();
            foreach (var e in _all)
                if (PhotoIndex.Match(e.Event, saved) is { } s) e.SetSaved(s.AlbumId, s.AlbumName);
            YearLabels.Clear();
            YearLabels.Add("Alle Jahre");
            foreach (var y in events.Select(e => e.Start.Year).Distinct().OrderByDescending(y => y))
                YearLabels.Add(y.ToString(CultureInfo.InvariantCulture));
            _yearIndex = 0;
            OnPropertyChanged(nameof(YearIndex));
            Filter();
            Status = events.Count == 0
                ? "Keine Ereignisse gefunden. Reisen brauchen Bilder mit GPS-Position; Anlässe mindestens 15 Bilder mit Uhrzeit."
                : $"{events.Count(e => e.Kind == EventKind.Trip):N0} Reisen und {events.Count(e => e.Kind == EventKind.Occasion):N0} Anlässe gefunden. " +
                  $"Zu Hause ist, wo die meisten Bilder mit GPS aufgenommen wurden; ab {EventFinder.AwayKm:0} km gilt als unterwegs.";
            _main.Log($"Ereignisse: {Status}");
        }
        catch (Exception ex)
        {
            Status = $"Fehler: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Filter()
    {
        int? year = YearIndex > 0 && YearIndex < YearLabels.Count && int.TryParse(YearLabels[YearIndex], out var y) ? y : null;
        Events.Clear();
        foreach (var e in _all)
        {
            if (year != null && e.Event.Start.Year != year && e.Event.End.Year != year) continue;
            if (KindIndex == 1 && !e.IsTrip || KindIndex == 2 && e.IsTrip) continue;
            Events.Add(e);
        }
        Summary = _all.Count == 0 ? "" : $"{Events.Count:N0} Ereignisse";
    }

    internal void Show(EventViewModel e)
    {
        _main.Recognition.ShowTimeSpan(e.Event.Start, e.Event.End);
        _main.ShowRecognition();
    }

    // ---- saving: an event becomes an album (and, if wanted, a folder of copies) --------------------

    internal async Task SaveAsync(EventViewModel e)
    {
        var recognition = _main.Recognition;
        var paths = e.Event.Pictures.Select(p => p.RelativePath).ToList();
        var (text, folder) = TextPrompt.Show("Ereignis speichern",
            $"Name für das Ereignis ({paths.Count:N0} Bilder). Es wird als Album gespeichert; Datum und Ort sind vorgeschlagen:",
            e.SuggestedName, "Auch als Ordner anlegen (Kopien der Bilder unter Alben\\<Name> im Archiv)", false);
        var name = text?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        if (recognition.AlbumNameProblem(name) is { } problem)
        {
            MessageBox.Show(problem, "ImageCommander", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (recognition.AlbumTargets.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            && MessageBox.Show($"Es gibt schon ein Album „{name}“. Die Bilder des Ereignisses dazulegen?", "ImageCommander",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            await recognition.AddImportedToAlbumAsync(name, paths);
            if (recognition.AlbumTargets.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { Id: { } id } album)
                return;
            var db = DatabasePath;
            await Task.Run(() => new PhotoIndex(db).SaveEvent(e.Event, id));
            e.SetSaved(id, album.Name);
            Status = $"„{album.Name}“ gespeichert ({paths.Count:N0} Bilder). Umbenennen und Ordner gehen auch später, hier oder unter Alben in Bilder ansehen.";
            _main.Log($"Ereignisse: {e.Title} als „{album.Name}“ gespeichert.");
            if (folder) await recognition.SyncAlbumsAsync([album]);
        }
        catch (Exception ex)
        {
            Status = $"Fehler: {ex.Message}";
        }
    }

    private AlbumItem? AlbumOf(EventViewModel e)
    {
        var album = _main.Recognition.AlbumTargets.FirstOrDefault(a => a.Id == e.AlbumId);
        if (album == null)
        {
            e.SetSaved(null, null); // the album was deleted meanwhile
            Status = "Das Album dieses Ereignisses gibt es nicht mehr; es kann neu gespeichert werden.";
        }
        return album;
    }

    internal async Task RenameAsync(EventViewModel e)
    {
        if (AlbumOf(e) is not { } album) return;
        await _main.Recognition.RenameAlbumAsync(album);
        if (_main.Recognition.AlbumTargets.FirstOrDefault(a => a.Id == album.Id) is { } renamed) e.SetSaved(renamed.Id, renamed.Name);
    }

    internal async Task FolderAsync(EventViewModel e)
    {
        if (AlbumOf(e) is not { } album) return;
        await _main.Recognition.SyncAlbumsAsync([album]);
        _main.Recognition.OpenAlbumFolder(album);
    }

    internal void ShowAlbum(EventViewModel e)
    {
        if (AlbumOf(e) is { Id: { } id }) _main.Recognition.ShowAlbum(id);
    }
}
