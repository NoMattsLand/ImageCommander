using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ImageCommander.Logic.Alignment;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Import;
using ImageCommander.Logic.Recognition;

namespace ImageCommander.UI.ViewModels;

/// <summary>One picture that is stored sideways, with a preview of how it is stored and how it will look.</summary>
public sealed class RotatedPictureViewModel : ObservableObject
{
    private readonly AlignmentViewModel _owner;
    private bool _thumbnailRequested;

    public RotatedPictureViewModel(AlignmentViewModel owner, string root, RotatedPicture picture, bool isHidden)
    {
        _owner = owner;
        _isHidden = isHidden;
        Picture = picture;
        FullPath = Path.Combine(root, picture.RelativePath);
        FixCommand = new RelayCommand(() => _ = _owner.FixAsync([this], allowReencode: true), () => !_owner.IsBusy && !IsFixed);
        ShowCommand = new RelayCommand(() =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{FullPath}\"") { UseShellExecute = true }); } catch { }
        });

        // Turns the stored thumbnail the way the fix turns the picture (EXIF: turn first, then mirror).
        var t = new TransformGroup();
        Transform[] steps = picture.Orientation switch
        {
            2 => [new ScaleTransform(-1, 1)],
            3 => [new RotateTransform(180)],
            4 => [new ScaleTransform(1, -1)],
            5 => [new RotateTransform(90), new ScaleTransform(-1, 1)],
            6 => [new RotateTransform(90)],
            7 => [new RotateTransform(90), new ScaleTransform(1, -1)],
            8 => [new RotateTransform(270)],
            _ => [],
        };
        foreach (var step in steps) t.Children.Add(step);
        t.Freeze();
        UprightTransform = t;
        _expectLossless = picture.Orientation is 3 or 6 or 8 && picture.Width % 16 == 0 && picture.Height % 16 == 0;
    }

    public RotatedPicture Picture { get; }
    public string FullPath { get; }
    public string RelativePath => Picture.RelativePath;
    public string Action => Picture.Description;
    public Transform UprightTransform { get; }

    private bool _expectLossless;
    /// <summary>90°/180° turns of pictures whose size is a multiple of 16 can be done without re-compressing.
    /// Set to false when a lossless attempt failed after all.</summary>
    public bool ExpectLossless
    {
        get => _expectLossless;
        set { if (Set(ref _expectLossless, value)) OnPropertyChanged(nameof(Details)); }
    }

    public string Details => $"{Picture.Width} × {Picture.Height}  ·  {PhoneImporter.FormatBytes(Picture.Size)}  ·  {Picture.Modified:dd.MM.yyyy}  ·  "
        + (ExpectLossless ? "verlustfrei" : "wird neu komprimiert (Qualität 95)");

    public ICommand FixCommand { get; }
    public ICommand ShowCommand { get; }

    private bool _isHidden;
    /// <summary>Shows a person hidden in the settings: listed, so it can be turned, but without its picture.</summary>
    public bool IsHidden
    {
        get => _isHidden;
        set
        {
            if (!Set(ref _isHidden, value)) return;
            _thumbnail = null;
            _thumbnailRequested = false;
            OnPropertyChanged(nameof(Thumbnail));
        }
    }

    private ImageSource? _thumbnail;
    /// <summary>The picture as stored, ignoring its orientation tag: what programs that ignore the tag show.
    /// Loaded when the row first becomes visible; never for a hidden picture.</summary>
    public ImageSource? Thumbnail
    {
        get
        {
            if (IsHidden) return null;
            if (!_thumbnailRequested)
            {
                _thumbnailRequested = true;
                _ = LoadThumbnailAsync();
            }
            return _thumbnail;
        }
        private set => Set(ref _thumbnail, value);
    }

    private bool _isFixed;
    public bool IsFixed { get => _isFixed; set { if (Set(ref _isFixed, value)) CommandManager.InvalidateRequerySuggested(); } }

    private string _result = "";
    public string Result { get => _result; set => Set(ref _result, value); }

    private async Task LoadThumbnailAsync()
    {
        var path = FullPath;
        try
        {
            var image = await Task.Run(() =>
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(path);
                bmp.CacheOption = BitmapCacheOption.OnLoad; // do not keep the file open: the fix replaces it
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.IgnoreImageCache;
                bmp.DecodePixelWidth = Picture.Width >= Picture.Height ? 160 : 0;
                bmp.DecodePixelHeight = Picture.Width >= Picture.Height ? 0 : 160;
                bmp.EndInit();
                bmp.Freeze();
                return (ImageSource)bmp;
            });
            if (!IsHidden) Thumbnail = image;
        }
        catch { /* no preview */ }
    }
}

public sealed class AlignmentViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly Dispatcher _dispatcher;
    private CancellationTokenSource? _cts;
    private Task? _running;

    public AlignmentViewModel(MainViewModel main, Dispatcher dispatcher)
    {
        _main = main;
        _dispatcher = dispatcher;
        ScanCommand = new RelayCommand(() => _running = ScanAsync(), () => !IsBusy);
        FixLosslessCommand = new RelayCommand(
            () => _running = FixAsync(Pictures.Where(p => !p.IsFixed && p.ExpectLossless).ToList(), allowReencode: false),
            () => !IsBusy && LosslessOpen > 0);
        FixReencodeCommand = new RelayCommand(
            () => _running = FixAsync(Pictures.Where(p => !p.IsFixed && !p.ExpectLossless).ToList(), allowReencode: true),
            () => !IsBusy && ReencodeOpen > 0);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
    }

    public ObservableCollection<RotatedPictureViewModel> Pictures { get; } = new();

    public ICommand ScanCommand { get; }
    /// <summary>Turns only pictures that can be turned without quality loss; the others are left alone.</summary>
    public ICommand FixLosslessCommand { get; }
    /// <summary>Turns the pictures that have to be decoded and saved again (quality 95).</summary>
    public ICommand FixReencodeCommand { get; }

    public int LosslessOpen => Pictures.Count(p => !p.IsFixed && p.ExpectLossless);
    public int ReencodeOpen => Pictures.Count(p => !p.IsFixed && !p.ExpectLossless);
    public string FixLosslessLabel => $"Verlustfrei korrigieren ({LosslessOpen:N0})";
    public string FixReencodeLabel => $"Neu komprimiert korrigieren ({ReencodeOpen:N0})";
    public ICommand CancelCommand { get; }

    private bool _maximizeParallel;
    /// <summary>Turn pictures with no limit on how many run at once (Windows' thread pool decides);
    /// otherwise at most 4. Read when a run starts.</summary>
    public bool MaximizeParallel { get => _maximizeParallel; set => Set(ref _maximizeParallel, value); }

    /// <summary>How many pictures the search and the fix handle at once; -1 lets .NET decide.</summary>
    private int ParallelLimit => MaximizeParallel ? -1 : Math.Clamp(Environment.ProcessorCount, 1, 4);

    public string Root => _main.DestinationRoot;
    /// <summary>Folder the scan looks in (shown in the tab).</summary>
    public string ScanFolder => ImageCommander.Logic.Infrastructure.ArchiveLayout.PhotosRoot(Root);

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set { if (Set(ref _isBusy, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    private double _progress;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }

    private string _progressText = "";
    public string ProgressText { get => _progressText; private set => Set(ref _progressText, value); }

    private string _status = "Noch nicht gesucht.";
    public string Status { get => _status; private set => Set(ref _status, value); }

    private string _summary = "";
    public string Summary { get => _summary; private set => Set(ref _summary, value); }

    /// <summary>The archive folder changed: the list belongs to the old one.</summary>
    public void Reset()
    {
        OnPropertyChanged(nameof(Root));
        OnPropertyChanged(nameof(ScanFolder));
        if (IsBusy) return;
        Pictures.Clear();
        Summary = "";
        Status = "Noch nicht gesucht.";
    }

    private async Task ScanAsync()
    {
        if (IsBusy) return;
        var root = Root;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        Progress = 0;
        Pictures.Clear();
        Summary = "";
        Status = "Suche Bilder…";
        try
        {
            var found = await Task.Run(() => Orientation.Scan(root,
                p => _dispatcher.BeginInvoke(() =>
                {
                    Progress = p.FilesTotal > 0 ? 100.0 * p.FilesDone / p.FilesTotal : 0;
                    ProgressText = $"{p.FilesDone:N0} von {p.FilesTotal:N0} JPEGs  ·  {p.Found:N0} nicht aufrecht";
                }),
                m => _main.Log($"Ausrichtung: {m}"),
                cts.Token, ParallelLimit));

            var hidden = await Task.Run(() => HiddenPaths(root));
            foreach (var p in found.OrderBy(p => p.RelativePath, StringComparer.OrdinalIgnoreCase))
                Pictures.Add(new RotatedPictureViewModel(this, root, p, hidden.Contains(p.RelativePath)));
            UpdateSummary();
            Status = found.Count == 0 ? "Fertig. Alle Bilder sind aufrecht gespeichert." : "Fertig.";
            _main.Log($"Ausrichtung: {found.Count} Bilder nicht aufrecht gespeichert.");
        }
        catch (OperationCanceledException) { Status = "Abgebrochen."; }
        catch (Exception ex)
        {
            Status = $"Fehler: {ex.Message}";
            _main.Log($"Ausrichtung: {Status}");
        }
        finally
        {
            IsBusy = false;
            ProgressText = "";
            _cts = null;
        }
    }

    internal async Task FixAsync(IReadOnlyList<RotatedPictureViewModel> items, bool allowReencode)
    {
        if (IsBusy || items.Count == 0) return;
        var root = Root;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        Progress = 0;
        int done = 0, ok = 0, failed = 0, reencoded = 0, skipped = 0;
        try
        {
            var (index, photos) = await Task.Run(() =>
            {
                var db = Path.Combine(root, PhotoIndex.FileName);
                return (CrcIndex.For(root), File.Exists(db) ? new PhotoIndex(db) : null);
            });
            var facesGate = new object();
            ProgressText = $"0 von {items.Count:N0}";

            // Several pictures are turned at once; each decodes the whole picture, so the count is kept small
            // unless the user asked for maximum parallelism (-1: no limit, the thread pool decides).
            // Results are handed to the UI thread, which alone touches the rows and the counters.
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = ParallelLimit,
                CancellationToken = cts.Token,
            };
            try
            {
                await Parallel.ForEachAsync(items, options, async (item, ct) =>
                {
                    OrientationFixResult? r = null;
                    Exception? error = null;
                    try
                    {
                        r = Orientation.Fix(root, item.RelativePath, index, allowReencode);
                        if (photos != null) lock (facesGate) KeepFaces(photos, root, r);
                    }
                    catch (Exception ex) { error = ex; }

                    await _dispatcher.InvokeAsync(() =>
                    {
                        if (r != null)
                        {
                            item.IsFixed = true;
                            item.Result = r.Lossless ? "Gedreht (verlustfrei)." : "Gedreht (neu komprimiert, Qualität 95).";
                            ok++;
                            if (!r.Lossless) reencoded++;
                            _main.Log($"Ausrichtung: {item.RelativePath} gedreht ({item.Action}), CRC {r.OldCrc} → {r.NewCrc}"
                                + (r.Lossless ? "" : ", neu komprimiert"));
                        }
                        else if (error is LosslessNotPossibleException)
                        {
                            // Left unchanged; it now belongs to the re-compress group.
                            skipped++;
                            item.ExpectLossless = false;
                            item.Result = "Nicht verlustfrei drehbar, unverändert. Mit \"Neu komprimiert korrigieren\" drehen.";
                        }
                        else
                        {
                            failed++;
                            item.Result = $"Fehler: {error!.Message}";
                            _main.Log($"Ausrichtung: {item.RelativePath} nicht gedreht: {error.Message}");
                        }
                        done++;
                        Progress = 100.0 * done / items.Count;
                        ProgressText = $"{done:N0} von {items.Count:N0}: {item.RelativePath}";
                    });
                });
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { /* pictures already started are finished */ }
            Status = $"{ok} gedreht" + (reencoded > 0 ? $" ({reencoded} davon neu komprimiert)" : "")
                + (skipped > 0 ? $", {skipped} nicht verlustfrei drehbar (unverändert)" : "")
                + (failed > 0 ? $", {failed} fehlgeschlagen" : "")
                + (cts.IsCancellationRequested ? ", abgebrochen" : "")
                + ". Die alten CRCs bleiben in _photo-index.db gespeichert, damit der Synch die Originale nicht erneut kopiert.";
        }
        catch (Exception ex)
        {
            Status = $"Fehler: {ex.Message}";
            _main.Log($"Ausrichtung: {Status}");
        }
        finally
        {
            IsBusy = false;
            ProgressText = "";
            _cts = null;
            UpdateSummary();
        }
        if (ok > 0) _main.Recognition.StartIndex(automatic: true); // sizes changed: refresh the photo index
    }

    /// <summary>Pictures showing a person hidden in the settings.</summary>
    private static HashSet<string> HiddenPaths(string root)
    {
        var db = Path.Combine(root, PhotoIndex.FileName);
        return File.Exists(db) ? new PhotoIndex(db).HiddenPaths() : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Someone was hidden or shown again: hide or show the listed pictures.</summary>
    public async Task UpdateHiddenAsync()
    {
        if (Pictures.Count == 0) return;
        var root = Root;
        try
        {
            var hidden = await Task.Run(() => HiddenPaths(root));
            foreach (var p in Pictures) p.IsHidden = hidden.Contains(p.RelativePath);
        }
        catch (Exception ex) { _main.Log($"Ausrichtung: ausgeblendete Bilder nicht lesbar: {ex.Message}"); }
    }

    /// <summary>The turned picture shows the same upright view, so its faces, names and rating move to its new content
    /// instead of being found again without names. Its resolution, orientation and EXIF data are read again:
    /// turning changes the stored pixel size.</summary>
    private void KeepFaces(PhotoIndex photos, string root, OrientationFixResult r)
    {
        try
        {
            var path = Path.Combine(root, r.RelativePath);
            photos.ContentRewritten(r.RelativePath, r.OldCrc, r.OldSize, r.NewCrc, r.NewSize,
                File.GetLastWriteTimeUtc(path), PictureDetails.Read(path));
        }
        catch (Exception ex)
        {
            // The picture is turned either way; at worst its faces are found again without names.
            _main.Log($"Ausrichtung: Gesichter von {r.RelativePath} nicht übernommen: {ex.Message}");
        }
    }

    private void UpdateSummary()
    {
        int open = Pictures.Count(p => !p.IsFixed);
        Summary = Pictures.Count == 0 ? "" : $"{open} von {Pictures.Count} Bildern nicht aufrecht gespeichert"
            + (open > 0 ? $"  ·  {LosslessOpen} verlustfrei drehbar, {ReencodeOpen} nur mit Neu-Komprimieren" : "");
        OnPropertyChanged(nameof(FixLosslessLabel));
        OnPropertyChanged(nameof(FixReencodeLabel));
        CommandManager.InvalidateRequerySuggested();
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_running is { } t) await Task.WhenAny(t, Task.Delay(TimeSpan.FromSeconds(10)));
    }
}
