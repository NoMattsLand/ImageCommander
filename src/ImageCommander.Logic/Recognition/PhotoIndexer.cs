using ImageCommander.Logic.Infrastructure;
using ImageCommander.Logic.Import;

namespace ImageCommander.Logic.Recognition;

public sealed record IndexProgress(int FilesTotal, int FilesDone, int Read, int Unchanged, string? CurrentFile);

public sealed record IndexResult(
    bool Completed,
    int Files,
    int Read,
    int Unchanged,
    int Failed,
    int Removed,
    int PlacesAssigned,
    string? Error = null);

/// <summary>Brings <see cref="PhotoIndex"/> up to date with the archive: reads capture time and GPS of new or
/// changed files, assigns place names, and drops files that are gone. Safe to cancel at any time.</summary>
public static class PhotoIndexer
{
    private const int BatchSize = 200;

    /// <param name="rereadAll">Read every file again, not only new and changed ones (e.g. after the app learned to
    /// store more about each picture). Faces, names, albums and ratings are kept.</param>
    public static IndexResult Run(
        PhotoIndex index,
        string root,
        bool includeVideos,
        GeoNamesGeocoder? geocoder,
        Action<IndexProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default,
        bool rereadAll = false)
    {
        int read = 0, unchanged = 0, failed = 0, done = 0, placed = 0;

        if (!Directory.Exists(root))
            return new IndexResult(false, 0, 0, 0, 0, 0, 0, $"Ordner nicht gefunden: {root}");

        List<FileInfo> files;
        try
        {
            files = ArchiveLayout.EnumerateFiles(root)
                .Where(f => MediaFiles.IsMedia(f.Name, includeVideos))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new IndexResult(false, 0, 0, 0, 0, 0, 0, $"Ordner kann nicht gelesen werden: {ex.Message}");
        }

        var stamps = index.LoadStamps();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var batch = new List<PhotoRecord>(BatchSize);
        long lastReport = 0;

        void Report(string? current, bool force = false)
        {
            var now = Environment.TickCount64;
            if (progress == null || (!force && now - lastReport < 150)) return;
            lastReport = now;
            progress(new IndexProgress(files.Count, done, read, unchanged, current));
        }

        try
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, file.FullName);
                seen.Add(relative);
                done++;

                try
                {
                    file.Refresh();
                    if (!rereadAll && stamps.TryGetValue(relative, out var s) && s.Size == file.Length
                        && s.ModifiedTicks == file.LastWriteTimeUtc.Ticks)
                    {
                        unchanged++;
                        Report(null);
                        continue;
                    }

                    var meta = PhotoMetadataReader.Read(file.FullName);
                    GeoPlace? place = null;
                    if (meta.Latitude is { } lat && meta.Longitude is { } lon && geocoder != null)
                    {
                        place = geocoder.Lookup(lat, lon);
                        if (place != null) placed++;
                    }
                    batch.Add(new PhotoRecord(relative, file.Length, file.LastWriteTimeUtc, meta.Taken, meta.Source,
                        meta.Latitude, meta.Longitude, place, meta.Details));
                    read++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++; // locked or vanished: tried again next run
                    log?.Invoke($"Kann {relative} nicht lesen: {ex.Message}");
                }

                if (batch.Count >= BatchSize) { index.Upsert(batch); batch.Clear(); }
                Report(relative);
            }

            index.Upsert(batch);
            batch.Clear();
        }
        catch (OperationCanceledException)
        {
            index.Upsert(batch); // keep what was read
            Report(null, force: true);
            return new IndexResult(false, done, read, unchanged, failed, 0, placed, "Abgebrochen");
        }

        int removed = index.RemoveAllExcept(seen);
        if (geocoder != null) placed += AssignPlaces(index, geocoder, ct);

        Report(null, force: true);
        return new IndexResult(true, done, read, unchanged, failed, removed, placed);
    }

    /// <summary>Gives a place name to every photo that has GPS but no place yet.</summary>
    public static int AssignPlaces(PhotoIndex index, GeoNamesGeocoder geocoder, CancellationToken ct = default)
    {
        var pending = index.WithoutPlace();
        var updates = new List<(string, GeoPlace?)>();
        int assigned = 0;
        foreach (var (path, lat, lon) in pending)
        {
            ct.ThrowIfCancellationRequested();
            var place = geocoder.Lookup(lat, lon);
            if (place == null) continue; // open sea or no place within reach: stays without name
            updates.Add((path, place));
            assigned++;
            if (updates.Count >= 1000) { index.SetPlaces(updates); updates.Clear(); }
        }
        index.SetPlaces(updates);
        return assigned;
    }
}
