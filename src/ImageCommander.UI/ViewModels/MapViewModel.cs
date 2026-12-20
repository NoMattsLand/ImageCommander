using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using ImageCommander.Logic.Recognition;

namespace ImageCommander.UI.ViewModels;

/// <summary>"Karte": every picture with a GPS position on an OpenStreetMap map, in clusters. A click on a cluster, or
/// "Bilder im Ausschnitt zeigen", shows those pictures in Bilder ansehen. Only map tiles are fetched from the
/// internet (and cached); no picture and no position leaves the PC.</summary>
public sealed partial class MapViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private bool _loading;

    public MapViewModel(MainViewModel main)
    {
        _main = main;
        LoadCommand = new RelayCommand(() => _ = LoadAsync());
        FitAllCommand = new RelayCommand(() => FitAllRequested?.Invoke(), () => Positions.Count > 0);
        ShowVisibleCommand = new RelayCommand(() => { if (VisibleArea is { } a) ShowArea(a, "Kartenausschnitt"); }, () => VisibleArea != null && Positions.Count > 0);
        OpenCopyrightCommand = new RelayCommand(() =>
        {
            try { Process.Start(new ProcessStartInfo("https://www.openstreetmap.org/copyright") { UseShellExecute = true }); } catch { }
        });
    }

    public ICommand LoadCommand { get; }
    public ICommand FitAllCommand { get; }
    public ICommand ShowVisibleCommand { get; }
    public ICommand OpenCopyrightCommand { get; }

    /// <summary>The positions changed (loaded); the map redraws.</summary>
    public event Action? PositionsChanged;

    /// <summary>The map should show all positions.</summary>
    public event Action? FitAllRequested;

    public IReadOnlyList<(double Lat, double Lon)> Positions { get; private set; } = [];

    /// <summary>Set by the map whenever it moves.</summary>
    public GeoArea? VisibleArea { get; set; }

    private string _status = "";
    public string Status { get => _status; private set => Set(ref _status, value); }

    public bool IsLoaded { get; private set; }

    public void Reset()
    {
        IsLoaded = false;
        Positions = [];
        PositionsChanged?.Invoke();
        ResetTimeline();
    }

    /// <summary>Loads the positions the first time the map is shown.</summary>
    public void EnsureLoaded()
    {
        if (!IsLoaded && !_loading) _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        var db = Path.Combine(_main.DestinationRoot, PhotoIndex.FileName);
        if (!File.Exists(db))
        {
            Status = "Das Archiv ist noch nicht analysiert (Analyse → Zeit, Ort und Bewertung).";
            return;
        }
        _loading = true;
        Status = "Lade Positionen…";
        try
        {
            Positions = await Task.Run(() => new PhotoIndex(db).Positions());
            IsLoaded = true;
            Status = Positions.Count == 0
                ? "Keine Bilder mit GPS-Position."
                : $"{Positions.Count:N0} Bilder mit GPS-Position. Kartendaten © OpenStreetMap-Mitwirkende (online geladen und zwischengespeichert; keine Bilder verlassen den PC).";
            PositionsChanged?.Invoke();
            FitAllRequested?.Invoke();
            CommandManager.InvalidateRequerySuggested();
        }
        catch (Exception ex)
        {
            Status = $"Positionen können nicht gelesen werden: {ex.Message}";
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>Shows the pictures of an area in Bilder ansehen.</summary>
    public void ShowArea(GeoArea area, string label)
    {
        int count = Positions.Count(p => area.Contains(p.Lat, p.Lon));
        var text = $"{label} ({count:N0} Bilder mit GPS)";
        _main.Recognition.ShowArea(area, text);
        _main.ShowRecognition();
    }
}
