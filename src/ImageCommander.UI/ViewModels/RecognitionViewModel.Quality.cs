using System.IO;
using System.Windows.Input;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Infrastructure;
using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Quality;

namespace ImageCommander.UI.ViewModels;

/// <summary>Rating the pictures (CLIP + LAION aesthetic score and sharpness, on this PC) and the "Qualität" filter.</summary>
public sealed partial class RecognitionViewModel
{
    private readonly string _modelDirectory = Path.Combine(AppPaths.DataDirectory, "models");
    private PictureQuality? _quality;
    private QualityStats? _qualityStats;

    public ICommand DownloadQualityModelCommand { get; private set; } = null!;

    private void InitQuality()
    {
        InitStars();
        DownloadQualityModelCommand = new RelayCommand(() => _running = DownloadQualityModelAsync(),
            () => !IsBusy && !IsQualityModelAvailable);
    }

    private bool _isQualityModelAvailable;
    public bool IsQualityModelAvailable
    {
        get => _isQualityModelAvailable;
        private set { if (Set(ref _isQualityModelAvailable, value)) OnPropertyChanged(nameof(IsQualityModelMissing)); }
    }

    public bool IsQualityModelMissing => !IsQualityModelAvailable;

    public string DownloadQualityModelLabel => $"Bewertungsmodell laden (ca. {QualityModels.TotalSize / 1024 / 1024} MB)";

    private string _qualityStatus = "";
    public string QualityStatus { get => _qualityStatus; private set => Set(ref _qualityStatus, value); }

    private void UpdateQualityStatus()
    {
        IsQualityModelAvailable = QualityModels.IsAvailable(_modelDirectory);
        if (!IsQualityModelAvailable)
        {
            QualityStatus = "Bilder bewerten: Eine KI schätzt, wie gelungen jedes Bild ist (Motiv, Licht, Aufbau) und ob es unscharf ist. " +
                            $"Dafür wird einmalig ein Modell geladen (ca. {QualityModels.TotalSize / 1024 / 1024} MB); danach läuft alles auf diesem PC.";
            return;
        }
        var s = _qualityStats;
        var counts = s == null ? ""
            : s.Rated == 0 ? "Noch keine Bilder bewertet. "
            : $"{s.Rated:N0} von {s.Pictures:N0} Bildern bewertet ({s.Blurry:N0} unscharf). ";
        QualityStatus = $"{counts}{QualityModels.Attribution}. Läuft auf diesem PC, keine Bilder verlassen ihn.";
    }

    // ---- filter and sort ------------------------------------------------------------------

    private QualityLevel _qualityLevel;

    /// <summary>0 all pictures, 1 good ones, 2 only the best (the ComboBox in the filter bar).</summary>
    public int QualityIndex
    {
        get => (int)_qualityLevel;
        set
        {
            var level = (QualityLevel)Math.Clamp(value, 0, 2);
            if (level == _qualityLevel) return;
            _qualityLevel = level;
            OnPropertyChanged();
            _ = SearchAsync();
        }
    }

    private string QualityLabel => _qualityLevel == QualityLevel.Best
        ? $"die besten {PhotoIndex.BestPercent} %"
        : $"gute Bilder (beste {PhotoIndex.GoodPercent} %)";

    /// <summary>Shown instead of "no hits" when a rating filter is on but nothing is rated yet.</summary>
    private bool QualityFilterHasNoRatings => (_qualityLevel != QualityLevel.All || _minStars > 0) && _qualityStats is { Rated: 0 };

    // ---- stars: rating at least n of 10 ---------------------------------------------------

    private int _minStars;

    /// <summary>The ten stars of the filter bar; the first <see cref="MinStars"/> are lit.</summary>
    public IReadOnlyList<StarViewModel> Stars { get; private set; } = [];

    /// <summary>Only pictures rated at least this (1–10); 0: no star filter.</summary>
    public int MinStars
    {
        get => _minStars;
        set
        {
            value = Math.Clamp(value, 0, 10);
            if (value == _minStars) return;
            _minStars = value;
            UpdateStars();
            _ = SearchAsync();
        }
    }

    private void InitStars()
    {
        Stars = Enumerable.Range(1, 10).Select(n => new StarViewModel(n, new RelayCommand(() => MinStars = MinStars == n ? 0 : n))).ToList();
    }

    private void UpdateStars()
    {
        foreach (var s in Stars) s.IsLit = s.Number <= _minStars;
        OnPropertyChanged(nameof(MinStars));
        OnPropertyChanged(nameof(StarsText));
    }

    /// <summary>"ab 6" next to the stars, empty when off.</summary>
    public string StarsText => _minStars > 0 ? $"ab {_minStars}" : "";

    // ---- rating ---------------------------------------------------------------------------

    private async Task DownloadQualityModelAsync()
    {
        if (IsBusy) return;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        _main.Log("Bilder: Lade Bewertungsmodell (CLIP von huggingface.co, LAION Aesthetic Predictor von github.com)");
        try
        {
            await QualityModels.DownloadAsync(_modelDirectory, s => _dispatcher.BeginInvoke(() => Status = s), cts.Token);
            Status = "Bewertungsmodell geladen. \"Bilder bewerten\" bewertet jetzt das Archiv.";
            _main.Log($"Bilder: {Status}");
        }
        catch (OperationCanceledException)
        {
            Status = "Download abgebrochen.";
        }
        catch (Exception ex)
        {
            Status = $"Bewertungsmodell konnte nicht geladen werden: {ex.Message}";
            _main.Log($"Bilder: {Status}");
        }
        finally
        {
            IsBusy = false;
            _cts = null;
            UpdateQualityStatus();
        }
    }
}

/// <summary>One star of the rating filter: a click shows only pictures rated at least its number (again: off).</summary>
public sealed class StarViewModel(int number, ICommand select) : ObservableObject
{
    public int Number { get; } = number;
    public ICommand SelectCommand { get; } = select;
    public string ToolTip => $"Nur Bilder mit Bewertung ab {Number} von 10 (erneut klicken: alle)";

    private bool _isLit;
    public bool IsLit { get => _isLit; set => Set(ref _isLit, value); }
}
