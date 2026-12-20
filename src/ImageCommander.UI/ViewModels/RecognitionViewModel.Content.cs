using System.IO;
using System.Numerics.Tensors;
using System.Windows;
using System.Windows.Input;
using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Similar;

namespace ImageCommander.UI.ViewModels;

/// <summary>Bilder ansehen: search by content (a text, or "more like the marked pictures"), the best-of selection and
/// "on this day".</summary>
public sealed partial class RecognitionViewModel
{
    private ContentFilter? _content;
    private string _contentLabel = "";
    private float[]? _contentVector;
    private bool _contentFromPictures;

    public ICommand ContentSearchCommand { get; private set; } = null!;
    public ICommand MoreLikeMarkedCommand { get; private set; } = null!;
    public ICommand BestOfCommand { get; private set; } = null!;
    public ICommand ShowOnThisDayCommand { get; private set; } = null!;

    private void InitContent()
    {
        ContentSearchCommand = new RelayCommand(() => _ = SearchContentAsync());
        MoreLikeMarkedCommand = new RelayCommand(() => _ = MoreLikeMarkedAsync(), () => Selected != null);
        BestOfCommand = new RelayCommand(() => _ = BestOfAsync(), () => File.Exists(DatabasePath) && !IsBusy);
        ShowOnThisDayCommand = new RelayCommand(ShowOnThisDay);
    }

    private string _contentText = "";
    /// <summary>What the pictures should show, e.g. "Hund am Strand"; Enter searches.</summary>
    public string ContentText { get => _contentText; set => Set(ref _contentText, value); }

    /// <summary>0 few, very fitting hits; 1 normal; 2 many, also loosely fitting.</summary>
    public int ContentBreadthIndex
    {
        get => _main.Viewer.ContentBreadth;
        set
        {
            value = Math.Clamp(value, 0, 2);
            if (_main.Viewer.ContentBreadth == value) return;
            _main.Viewer.ContentBreadth = value;
            _main.SaveSettings();
            OnPropertyChanged();
            if (_contentVector != null) _ = ApplyContentAsync(_contentVector, _contentLabel, _contentFromPictures);
        }
    }

    // CLIP text-to-picture scores: a good match reaches 0.27–0.30, unrelated pictures stay below 0.22.
    private static readonly float[] TextFloor = [0.25f, 0.24f, 0.225f];
    private static readonly float[] TextBelowTop = [0.025f, 0.04f, 0.06f];
    // picture-to-picture: the same scene is above 0.9, the same kind of motif above 0.8
    private static readonly float[] PictureMin = [0.88f, 0.82f, 0.76f];

    private async Task SearchContentAsync()
    {
        var text = ContentText.Trim();
        if (text.Length == 0)
        {
            if (_content != null) RemoveFilter(FilterKind.Content);
            return;
        }
        if (!File.Exists(DatabasePath)) return;
        ResultText = "Inhaltssuche: lade Modell…";
        var encoder = await _main.Content.GetAsync(s => ResultText = s);
        if (encoder == null) return;
        var vector = await Task.Run(() => encoder.EmbedQuery(text));
        await ApplyContentAsync(vector, $"„{text}“", fromPictures: false);
    }

    private async Task ApplyContentAsync(float[] vector, string label, bool fromPictures)
    {
        var db = DatabasePath;
        int breadth = ContentBreadthIndex;
        float min;
        if (fromPictures) min = PictureMin[breadth];
        else
        {
            var top = await Task.Run(() => new PhotoIndex(db).ContentTopScore(vector));
            if (top == null)
            {
                ResultText = "Noch keine Bilder bewertet: Die Inhaltssuche nutzt die KI-Merkmale aus Analyse → Bewertung.";
                return;
            }
            min = Math.Max(TextFloor[breadth], top.Value - TextBelowTop[breadth]);
        }
        _contentVector = vector;
        _contentFromPictures = fromPictures;
        _contentLabel = label;
        _content = new ContentFilter(vector, min);
        SyncSelection();
        await SearchAsync();
    }

    /// <summary>"Ähnliche zeigen": pictures that look like the marked ones (their embeddings averaged).</summary>
    private async Task MoreLikeMarkedAsync()
    {
        var marked = MarkedHits();
        if (marked.Count == 0) return;
        var db = DatabasePath;
        var paths = marked.Select(h => h.RelativePath).ToList();
        var embeddings = await Task.Run(() => new PhotoIndex(db).EmbeddingsOf(paths));
        if (embeddings.Count == 0)
        {
            MessageBox.Show("Die markierten Bilder sind noch nicht bewertet. Ähnliche lassen sich erst nach Analyse → Bewertung finden.",
                "Ähnliche zeigen", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var mean = new float[embeddings[0].Length];
        foreach (var e in embeddings) TensorPrimitives.Add(mean, e, mean);
        Logic.Recognition.Faces.FaceEmbedder.Normalize(mean);
        ContentText = "";
        var label = marked.Count == 1 ? $"ähnlich wie {marked[0].FileName}" : $"ähnlich wie {marked.Count} Bilder";
        await ApplyContentAsync(mean, label, fromPictures: true);
    }

    // ---- best of ------------------------------------------------------------------------------

    /// <summary>Picks the best, different pictures of the current filter and puts them into a new album.</summary>
    private async Task BestOfAsync()
    {
        var answer = TextPrompt.Show("Beste Auswahl",
            $"Wie viele Bilder? Gewählt werden die am besten bewerteten, scharfen Bilder {ScopeText}, " +
            "ohne zwei gleiche Motive und über die Tage verteilt. Sie kommen in ein neues Album.", "50");
        if (!int.TryParse(answer?.Trim(), out int count) || count <= 0) return;
        count = Math.Min(count, 2000);
        var db = DatabasePath;
        var query = CurrentQuery(int.MaxValue);
        ResultText = "Wähle die besten Bilder…";
        List<SimilarityItem> best;
        try
        {
            best = await Task.Run(() => BestSelection.Pick(new PhotoIndex(db).RatedItems(query), count));
        }
        catch (Exception ex)
        {
            ResultText = $"Beste Auswahl fehlgeschlagen: {ex.Message}";
            return;
        }
        if (best.Count == 0)
        {
            ResultText = "Keine bewerteten Bilder für diese Filter. Die Auswahl braucht die Bewertung (Analyse → Bewertung).";
            return;
        }
        var scope = ActiveFilters.Count == 0 ? "Archiv" : string.Join(", ", ActiveFilters.Select(f => f.Label));
        var name = AskAlbumName($"Album für die {best.Count} besten Bilder", $"Beste {scope}", null);
        if (name == null)
        {
            ResultText = "Beste Auswahl abgebrochen.";
            return;
        }
        await AddImportedToAlbumAsync(name, best.Select(b => b.RelativePath).ToList());
        if (AlbumTargets.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } album)
        {
            ClearAllFilters(keepGps: false);
            ApplyAlbum(album);
        }
    }

    /// <summary>Creates (or extends) an album with these pictures and shows it; used by the Ereignisse tab.</summary>
    internal async Task SaveAsAlbumAsync(string suggestedName, IReadOnlyList<string> paths)
    {
        var name = AskAlbumName($"Album mit {paths.Count} Bildern", suggestedName, null);
        if (name == null) return;
        await AddImportedToAlbumAsync(name, paths);
        if (AlbumTargets.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } album)
        {
            ClearAllFilters(keepGps: false);
            ApplyAlbum(album);
            _main.ShowRecognition();
        }
    }

    /// <summary>Opens the album in Bilder ansehen (other filters cleared).</summary>
    internal void ShowAlbum(long albumId)
    {
        if (AlbumTargets.FirstOrDefault(a => a.Id == albumId) is not { } album) return;
        ClearAllFilters(keepGps: false);
        ApplyAlbum(album);
        _main.ShowRecognition();
    }

    // ---- on this day --------------------------------------------------------------------------

    private string _onThisDayText = "";
    /// <summary>"An diesem Tag: 37 Bilder aus 8 Jahren"; empty if there are none.</summary>
    public string OnThisDayText { get => _onThisDayText; private set { if (Set(ref _onThisDayText, value)) OnPropertyChanged(nameof(HasOnThisDay)); } }

    public bool HasOnThisDay => OnThisDayText.Length > 0;

    private async Task UpdateOnThisDayAsync()
    {
        var db = DatabasePath;
        if (!File.Exists(db)) { OnThisDayText = ""; return; }
        try
        {
            var (pictures, years) = await Task.Run(() => new PhotoIndex(db).OnThisDayCount(DateTime.Today));
            OnThisDayText = pictures == 0 ? ""
                : $"An diesem Tag ({DateTime.Today:dd.MM.}): {pictures:N0} Bild{(pictures == 1 ? "" : "er")} aus {years} Jahr{(years == 1 ? "" : "en")}";
        }
        catch (Exception)
        {
            OnThisDayText = "";
        }
    }
}
