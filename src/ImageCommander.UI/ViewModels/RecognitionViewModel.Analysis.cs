using System.IO;
using System.Windows;
using System.Windows.Input;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Quality;

namespace ImageCommander.UI.ViewModels;

// Analyse → Zeit, Ort und Bewertung: what to analyse (one or both), run in one pass over the archive.
public sealed partial class RecognitionViewModel
{
    private bool _analyzeTimeAndPlace = true;
    /// <summary>Read capture time, GPS, place, resolution, rotation and EXIF data of new and changed files.</summary>
    public bool AnalyzeTimeAndPlace
    {
        get => _analyzeTimeAndPlace;
        set { if (Set(ref _analyzeTimeAndPlace, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    private bool _analyzeRating = true;
    /// <summary>Rate pictures not rated yet (only possible once the rating model is downloaded).</summary>
    public bool AnalyzeRating
    {
        get => _analyzeRating;
        set { if (Set(ref _analyzeRating, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    private bool _analyzeSimilarity;
    /// <summary>Also rate again pictures rated before "Ähnliche Bilder" existed, so they get its hash and embedding.</summary>
    public bool AnalyzeSimilarity
    {
        get => _analyzeSimilarity;
        set { if (Set(ref _analyzeSimilarity, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    private bool _analyzeFaces = true;
    /// <summary>Also look for faces in new pictures and group them (only once the face models are downloaded).</summary>
    public bool AnalyzeFaces
    {
        get => _analyzeFaces;
        set { if (Set(ref _analyzeFaces, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    private bool FacesChosen => AnalyzeFaces && _main.People?.IsModelAvailable == true;

    /// <summary>"Analysieren": what is ticked, in one go; faces last (they need time and place).</summary>
    private async Task AnalyzeAllAsync()
    {
        bool rating = RatingChosen || SimilarityChosen;
        bool faces = FacesChosen;
        if (AnalyzeTimeAndPlace || rating)
        {
            await AnalyzeAsync(AnalyzeTimeAndPlace, rating, rereadAll: false, automatic: false, similarity: SimilarityChosen);
            if (Status.StartsWith("Abgebrochen", StringComparison.Ordinal) || Status.StartsWith("Fehler", StringComparison.Ordinal)) return;
        }
        if (faces) await _main.People.StartScan(automatic: false, indexDone: AnalyzeTimeAndPlace);
    }

    private bool RatingChosen => AnalyzeRating && IsQualityModelAvailable;

    private bool SimilarityChosen => AnalyzeSimilarity && IsQualityModelAvailable;

    /// <summary>After a sync: time and place of the new pictures, and their rating once the user rated before,
    /// in one pass. Nothing if the first, long analysis has not been started by the user yet.</summary>
    public Task RunAfterImportAsync()
    {
        if (IsBusy || !File.Exists(DatabasePath)) return Task.CompletedTask;
        bool rate = IsQualityModelAvailable && _qualityStats is { Rated: > 0 };
        return _running = AnalyzeAsync(timeAndPlace: true, rating: rate, rereadAll: false, automatic: true);
    }

    private void RereadAll()
    {
        if (MessageBox.Show(
                "Wirklich alle Dateien neu einlesen?\n\n" +
                "Jede Datei im Archiv wird noch einmal gelesen, auch unveränderte. Das dauert so lange wie die erste Analyse " +
                "(bei vielen tausend Bildern eine längere Zeit) und belastet die Festplatte.\n\n" +
                "Gesichter, Namen, Alben und Bewertungen bleiben erhalten. Für neue Bilder genügt „Analysieren“.",
                "Alles neu einlesen", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        _running = AnalyzeAsync(true, RatingChosen || SimilarityChosen, rereadAll: true, automatic: false, similarity: SimilarityChosen);
    }

    /// <param name="similarity">Rate again pictures rated without the similarity data (needs <paramref name="rating"/>).</param>
    private async Task AnalyzeAsync(bool timeAndPlace, bool rating, bool rereadAll, bool automatic, bool similarity = false)
    {
        if (IsBusy || (!timeAndPlace && !rating)) return;
        var root = _main.DestinationRoot;
        var db = DatabasePath;
        var options = new AnalysisOptions(timeAndPlace, rating, rereadAll, _main.IncludeVideos, Similarity: rating && similarity);
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        Progress = 0;
        ProgressText = "";
        var what = timeAndPlace && rating ? "Zeit, Ort und Bewertung" : timeAndPlace ? "Zeit und Ort" : "Bewertung";
        _main.Log($"Bilder: Analyse ({what}) gestartet{(automatic ? " (nach Synch)" : rereadAll ? ", alle Dateien neu einlesen" : "")}.");

        try
        {
            var geocoder = timeAndPlace ? await GetGeocoderAsync() : null;
            PictureQuality? analyzer = null;
            if (rating)
            {
                Status = "Lade Bewertungsmodell…";
                var modelDir = _modelDirectory;
                _quality ??= await Task.Run(() => PictureQuality.Load(modelDir));
                analyzer = _quality;
            }
            Status = "Suche Dateien…";

            var result = await Task.Run(() => ArchiveAnalyzer.Run(
                new PhotoIndex(db), root, options, geocoder, analyzer, CrcIndex.For(root),
                progress: p => _dispatcher.BeginInvoke(() => ShowAnalysisProgress(p, timeAndPlace, rating)),
                log: m => _main.Log($"Bilder: {m}"),
                ct: cts.Token));

            var parts = new List<string> { $"{result.Files:N0} Dateien" };
            if (timeAndPlace) parts.Add($"{result.Read:N0} gelesen, {result.Unchanged:N0} unverändert");
            if (result.PlacesAssigned > 0) parts.Add($"{result.PlacesAssigned:N0} Orte zugeordnet");
            if (rating) parts.Add($"{result.Rated:N0} neu bewertet" + (result.AlreadyRated > 0 ? $", {result.AlreadyRated:N0} schon bewertet" : ""));
            if (result.Unreadable > 0) parts.Add($"{result.Unreadable:N0} Bilder nicht dekodierbar");
            if (result.Removed > 0) parts.Add($"{result.Removed:N0} entfernt");
            if (result.Failed > 0) parts.Add($"{result.Failed:N0} nicht lesbar");
            var counts = string.Join(", ", parts);
            Status = result.Completed ? $"Fertig. {counts}." : $"{result.Error}. {counts}. Bereits Gelesenes ist gespeichert.";
            _main.Log($"Bilder: {Status}");
        }
        catch (Exception ex)
        {
            Status = $"Fehler: {ex.Message}";
            _main.Log($"Bilder: {Status}");
        }
        finally
        {
            IsBusy = false;
            ProgressText = "";
            _cts = null;
        }

        await RefreshListsAsync();
        await SearchAsync();
        if (rating) await _main.Similar.RefreshStatsAsync();
    }

    private void ShowAnalysisProgress(AnalysisProgress p, bool timeAndPlace, bool rating)
    {
        if (!IsBusy) return;
        Progress = p.FilesTotal > 0 ? 100.0 * p.FilesDone / p.FilesTotal : 0;
        ProgressText = $"{p.FilesDone:N0} von {p.FilesTotal:N0} Dateien"
            + (timeAndPlace ? $"  ·  {p.Read:N0} gelesen" : "")
            + (rating ? $"  ·  {p.Rated:N0} bewertet" : "");
        Status = p.CurrentFile is { } f ? $"Analysiere {f}" : "Prüfe…";
    }
}
