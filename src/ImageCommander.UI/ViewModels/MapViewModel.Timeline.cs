using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Events;
using ImageCommander.Logic.Recognition.Similar;

namespace ImageCommander.UI.ViewModels;

/// <summary>An entry of the route list: all trips, the trips of one year, or one trip.</summary>
public sealed record RouteChoice(string Label, IReadOnlyList<PhotoEvent> Trips);

/// <summary>"Karte" → Zeitleiste: the trips found in Ereignisse as a route of arrows, with a time slider and a little
/// car that drives along it.</summary>
public sealed partial class MapViewModel
{
    /// <summary>How long (in slider units) the car stays at a place and needs for a leg; real time would make it
    /// sit at home for months and cross a country in a blink.</summary>
    private const double StayUnits = 1.0, HomeUnits = 0.5, LegUnits = 1.6;

    private (double Lat, double Lon)? _home;
    private List<PhotoEvent> _trips = [];
    private double[] _stopStart = [];  // slider value at which the car arrives at stop i
    private DispatcherTimer? _timer;
    private DateTime _lastTick;
    private ThumbnailLoader? _thumbnails;

    /// <summary>The route changed: the map draws it and fits it into view.</summary>
    public event Action? RouteChanged;

    /// <summary>The car moved.</summary>
    public event Action? ProgressChanged;

    public ObservableCollection<RouteChoice> RouteChoices { get; } = new();
    public IReadOnlyList<RouteStop> Stops { get; private set; } = [];
    public string[] SpeedLabels { get; } = ["Langsam", "Normal", "Schnell", "Sehr schnell"];
    private static readonly double[] Speeds = [0.6, 1.2, 2.5, 5];

    private bool _showTimeline;
    /// <summary>The map shows the route with the car instead of only the picture circles.</summary>
    public bool ShowTimeline
    {
        get => _showTimeline;
        set
        {
            if (!Set(ref _showTimeline, value)) return;
            if (!value) Pause();
            else if (RouteChoices.Count == 0) _ = LoadTripsAsync();
            RouteChanged?.Invoke();
        }
    }

    private string _timelineStatus = "";
    public string TimelineStatus { get => _timelineStatus; private set => Set(ref _timelineStatus, value); }

    private int _routeIndex = -1;
    public int RouteIndex
    {
        get => _routeIndex;
        set
        {
            if (!Set(ref _routeIndex, value)) return;
            Pause();
            var choice = value >= 0 && value < RouteChoices.Count ? RouteChoices[value] : null;
            Stops = choice == null ? [] : TripRoute.Build(choice.Trips, _home);
            BuildSchedule();
            _progress = -1;
            Progress = 0;
            RouteChanged?.Invoke();
        }
    }

    private int _speedIndex = 1;
    public int SpeedIndex { get => _speedIndex; set => Set(ref _speedIndex, Math.Clamp(value, 0, Speeds.Length - 1)); }

    private double _maximum;
    public double Maximum { get => _maximum; private set => Set(ref _maximum, value); }

    private double _progress;
    /// <summary>Position on the route: the slider value.</summary>
    public double Progress
    {
        get => _progress;
        set
        {
            value = Math.Clamp(value, 0, Maximum);
            if (!Set(ref _progress, value)) return;
            UpdateCurrent();
            ProgressChanged?.Invoke();
        }
    }

    private bool _isPlaying;
    public bool IsPlaying
    {
        get => _isPlaying;
        private set { if (Set(ref _isPlaying, value)) OnPropertyChanged(nameof(PlayLabel)); }
    }

    public string PlayLabel => IsPlaying ? "⏸  Pause" : "▶  Abspielen";

    private ICommand? _playCommand;
    public ICommand PlayCommand => _playCommand ??= new RelayCommand(() => { if (IsPlaying) Pause(); else Play(); }, () => Stops.Count > 1);

    private ICommand? _stepCommand;
    /// <summary>Jumps to the next (parameter "1") or previous ("-1") place.</summary>
    public ICommand StepCommand => _stepCommand ??= new RelayCommand<string>(s => Step(s == "-1" ? -1 : 1), _ => Stops.Count > 1);

    private ICommand? _showStopCommand;
    /// <summary>The pictures of the current place (or of the trip while driving) in Bilder ansehen.</summary>
    public ICommand ShowStopCommand => _showStopCommand ??= new RelayCommand(ShowCurrentStop, () => CurrentStop is { IsHome: false });

    // ---- what the car is doing ---------------------------------------------------------------------

    /// <summary>Leg from stop <see cref="From"/> to <see cref="To"/>; <see cref="Fraction"/> 0 while staying at From.</summary>
    public int From { get; private set; }
    public int To { get; private set; }
    public double Fraction { get; private set; }

    public RouteStop? CurrentStop { get; private set; }

    private string _dateText = "";
    public string DateText { get => _dateText; private set => Set(ref _dateText, value); }

    private string _placeText = "";
    public string PlaceText { get => _placeText; private set => Set(ref _placeText, value); }

    private ImageSource? _cover;
    public ImageSource? Cover { get => _cover; private set => Set(ref _cover, value); }
    public bool HasCover => Cover != null;

    private void BuildSchedule()
    {
        _stopStart = new double[Stops.Count];
        double t = 0;
        for (int i = 0; i < Stops.Count; i++)
        {
            _stopStart[i] = t;
            t += Stops[i].IsHome ? HomeUnits : StayUnits;
            if (i + 1 < Stops.Count) t += LegUnits;
        }
        Maximum = Math.Max(0, t - (Stops.Count > 0 && Stops[^1].IsHome ? HomeUnits : StayUnits));
        CommandManager.InvalidateRequerySuggested();
    }

    private double StayOf(int i) => Stops[i].IsHome ? HomeUnits : StayUnits;

    private void UpdateCurrent()
    {
        if (Stops.Count == 0)
        {
            CurrentStop = null; DateText = ""; PlaceText = ""; Cover = null; OnPropertyChanged(nameof(HasCover));
            return;
        }
        int i = Array.FindLastIndex(_stopStart, s => s <= Progress + 1e-9);
        if (i < 0) i = 0;
        double into = Progress - _stopStart[i];
        var de = CultureInfo.GetCultureInfo("de-DE");
        var stop = Stops[i];
        if (into <= StayOf(i) || i == Stops.Count - 1)
        {
            From = To = i;
            Fraction = 0;
            CurrentStop = stop;
            DateText = stop.Arrive.Date == stop.Leave.Date
                ? stop.Arrive.ToString("ddd, dd.MM.yyyy", de)
                : $"{stop.Arrive.ToString("ddd, dd.MM.", de)} – {stop.Leave.ToString("ddd, dd.MM.yyyy", de)}";
            PlaceText = stop.IsHome ? "Zu Hause"
                : $"{stop.Place ?? "Unterwegs"}  ·  {stop.Pictures:N0} Bild{(stop.Pictures == 1 ? "" : "er")}" + (stop.Trip != null ? $"  ·  {stop.Trip}" : "");
            SetCover(stop.Cover);
        }
        else
        {
            From = i;
            To = i + 1;
            Fraction = Math.Clamp((into - StayOf(i)) / LegUnits, 0, 1);
            CurrentStop = null;
            var a = Stops[i];
            var b = Stops[i + 1];
            var when = a.Leave + TimeSpan.FromTicks((long)((b.Arrive - a.Leave).Ticks * Fraction));
            DateText = when.ToString("ddd, dd.MM.yyyy", de);
            double km = SimilarPictures.DistanceKm(a.Lat, a.Lon, b.Lat, b.Lon);
            PlaceText = $"{(IsFlight(i) ? "Flug" : "Fahrt")} nach {(b.IsHome ? "Hause" : b.Place ?? "…")}  ·  {km:N0} km";
        }
        OnPropertyChanged(nameof(CurrentStop));
    }

    /// <summary>Long legs are flown: the map shows a plane there.</summary>
    public bool IsFlight(int leg) =>
        leg + 1 < Stops.Count && SimilarPictures.DistanceKm(Stops[leg].Lat, Stops[leg].Lon, Stops[leg + 1].Lat, Stops[leg + 1].Lon) > 700;

    private void SetCover(string? relativePath)
    {
        if (relativePath == null) { Cover = null; OnPropertyChanged(nameof(HasCover)); return; }
        _thumbnails ??= new ThumbnailLoader(Application.Current.Dispatcher);
        var path = Path.Combine(_main.DestinationRoot, relativePath);
        Cover = _thumbnails.Get(path, 320, () => { if (CurrentStop?.Cover == relativePath) SetCover(relativePath); });
        OnPropertyChanged(nameof(HasCover));
    }

    // ---- playing ---------------------------------------------------------------------------------

    private void Play()
    {
        if (Stops.Count < 2) return;
        if (Progress >= Maximum - 1e-6) Progress = 0;
        _timer ??= CreateTimer();
        _lastTick = DateTime.UtcNow;
        _timer.Start();
        IsPlaying = true;
    }

    private void Pause()
    {
        _timer?.Stop();
        IsPlaying = false;
    }

    private DispatcherTimer CreateTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            var now = DateTime.UtcNow;
            double dt = Math.Min(0.1, (now - _lastTick).TotalSeconds);
            _lastTick = now;
            Progress += dt * Speeds[SpeedIndex];
            if (Progress >= Maximum) Pause();
        };
        return timer;
    }

    private void Step(int direction)
    {
        if (Stops.Count == 0) return;
        Pause();
        int i = Array.FindLastIndex(_stopStart, s => s <= Progress + 1e-9);
        int target = direction > 0 ? Math.Min(Stops.Count - 1, i + 1)
            : Progress - _stopStart[Math.Max(0, i)] > 1e-6 ? Math.Max(0, i) : Math.Max(0, i - 1);
        Progress = Math.Min(Maximum, _stopStart[target]);
    }

    private void ShowCurrentStop()
    {
        if (CurrentStop is not { IsHome: false } stop) return;
        const double pad = 0.03; // about 3 km: the pictures of this place
        _main.Recognition.ShowArea(new GeoArea(stop.Lat - pad, stop.Lon - pad * 1.5, stop.Lat + pad, stop.Lon + pad * 1.5),
            $"{stop.Place ?? "Ort"} ({stop.Arrive:dd.MM.yyyy})");
        _main.ShowRecognition();
    }

    // ---- loading the trips -----------------------------------------------------------------------

    private async Task LoadTripsAsync()
    {
        var db = Path.Combine(_main.DestinationRoot, PhotoIndex.FileName);
        if (!File.Exists(db)) { TimelineStatus = "Das Archiv ist noch nicht analysiert."; return; }
        TimelineStatus = "Suche Reisen…";
        try
        {
            var (trips, home) = await Task.Run(() =>
            {
                var items = new PhotoIndex(db).TimelineItems();
                var events = EventFinder.Find(items);
                return (events.Where(e => e.Kind == EventKind.Trip).OrderBy(e => e.Start).ToList(), EventFinder.FindHome(items));
            });
            _trips = trips;
            _home = home;
            RouteChoices.Clear();
            if (trips.Count == 0)
            {
                TimelineStatus = "Keine Reisen gefunden (dafür braucht es Bilder mit GPS-Position fern von zu Hause).";
                return;
            }
            foreach (var year in trips.GroupBy(t => t.Start.Year).OrderByDescending(g => g.Key))
                RouteChoices.Add(new RouteChoice($"Alle Reisen {year.Key} ({year.Count()})", year.ToList()));
            RouteChoices.Add(new RouteChoice($"Alle Reisen ({trips.Count})", trips));
            foreach (var t in trips.OrderByDescending(t => t.Start))
                RouteChoices.Add(new RouteChoice($"{t.Start:dd.MM.yyyy}  {t.Title.Replace("Reise: ", "")}", [t]));
            TimelineStatus = $"{trips.Count} Reisen aus Ereignisse. ▶ fährt die Route ab, der Schieber wählt den Zeitpunkt.";
            _routeIndex = -1;
            RouteIndex = 0;
        }
        catch (Exception ex)
        {
            TimelineStatus = $"Fehler: {ex.Message}";
        }
    }

    /// <summary>Another archive: the trips are found again when the timeline is shown next.</summary>
    private void ResetTimeline()
    {
        Pause();
        RouteChoices.Clear();
        _trips = [];
        Stops = [];
        _routeIndex = -1;
        OnPropertyChanged(nameof(RouteIndex));
        BuildSchedule();
        _progress = 0;
        UpdateCurrent();
        if (ShowTimeline) _ = LoadTripsAsync();
        RouteChanged?.Invoke();
    }
}
