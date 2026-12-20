using System.IO;
using System.Windows;
using ImageCommander.Logic.Infrastructure;
using ImageCommander.Logic.Recognition.Content;

namespace ImageCommander.UI.ViewModels;

/// <summary>The CLIP text model, shared by the content search in Bilder ansehen and by Aufräumen. Loaded once, on first
/// use; downloaded (about 63 MB) after asking.</summary>
public sealed class ContentService
{
    private readonly MainViewModel _main;
    private Task<ClipTextEncoder>? _encoder;

    public ContentService(MainViewModel main) => _main = main;

    public string ModelDirectory { get; } = Path.Combine(AppPaths.DataDirectory, "models");

    public bool IsAvailable => ContentModels.IsAvailable(ModelDirectory);

    public static string SizeText => $"{ContentModels.TotalSize / 1024 / 1024} MB";

    /// <summary>The encoder; downloads the model first if the user agrees. Null if not available (declined or failed;
    /// <paramref name="status"/> got the reason).</summary>
    public async Task<ClipTextEncoder?> GetAsync(Action<string> status, CancellationToken ct = default)
    {
        if (!IsAvailable)
        {
            if (MessageBox.Show(
                    "Für die Suche nach Bildinhalten (z. B. „Hund“, „Strand“, „Schnee“) wird einmalig der Textteil des " +
                    $"KI-Modells CLIP geladen (ca. {SizeText}, von huggingface.co). Danach läuft alles auf diesem PC; " +
                    "keine Bilder und keine Suchbegriffe verlassen ihn.\n\nJetzt laden?",
                    "Inhaltssuche", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                status("Inhaltssuche: Modell nicht geladen.");
                return null;
            }
            try
            {
                _main.Log("Inhaltssuche: Lade CLIP-Textmodell von huggingface.co");
                await ContentModels.DownloadAsync(ModelDirectory, s => Application.Current.Dispatcher.BeginInvoke(() => status(s)), ct);
                _main.Log("Inhaltssuche: Modell geladen.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                status($"Inhaltsmodell konnte nicht geladen werden: {ex.Message}");
                _main.Log($"Inhaltssuche: Download fehlgeschlagen: {ex.Message}");
                return null;
            }
        }
        if (_encoder == null || _encoder.IsFaulted)
        {
            var dir = ModelDirectory;
            _encoder = Task.Run(() => ClipTextEncoder.Load(dir));
        }
        try
        {
            return await _encoder;
        }
        catch (Exception ex)
        {
            status($"Inhaltsmodell kann nicht geladen werden: {ex.Message}");
            return null;
        }
    }
}
