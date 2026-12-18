using System.Collections.Concurrent;
using System.IO.Hashing;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Import;
using ImageCommander.Logic.Infrastructure;
using ImageCommander.Logic.Recognition.Quality;

namespace ImageCommander.Logic.Recognition;

/// <param name="TimeAndPlace">Capture time, GPS position, place, resolution, rotation and EXIF data of new and changed files.</param>
/// <param name="Rating">AI rating of pictures not rated yet (needs the rating model).</param>
/// <param name="RereadAll">Time and place: read unchanged files again too.</param>
/// <param name="Similarity">Rating, and also rate again pictures rated before "Ähnliche Bilder" existed, so every rated
/// picture gets the hash and CLIP embedding it compares. New ratings always store them.</param>
public sealed record AnalysisOptions(bool TimeAndPlace, bool Rating, bool RereadAll = false, bool IncludeVideos = false,
    bool Similarity = false);

public sealed record AnalysisProgress(int FilesTotal, int FilesDone, int Read, int Rated, string? CurrentFile);

public sealed record AnalysisResult(
    bool Completed,
    int Files,
    int Read,
    int Unchanged,
    int Rated,
    int AlreadyRated,
    int Unreadable,
    int Failed,
    int Removed,
    int PlacesAssigned,
    string? Error = null);

/// <summary>Time and place (<see cref="PhotoIndexer"/>) and rating (<see cref="QualityIndexer"/>) in one pass over the
/// archive: a picture that needs both is read from disk once, its metadata taken from the same bytes the rating
/// decodes. Several files at once; can be cancelled at any time, everything finished is kept.</summary>
public static class ArchiveAnalyzer
{
    private const int BatchSize = 100;

    public static AnalysisResult Run(
        PhotoIndex index,
        string root,
        AnalysisOptions options,
        GeoNamesGeocoder? geocoder = null,
        IQualityAnalyzer? analyzer = null,
        CrcIndex? crcIndex = null,
        int parallelism = 0,
        Action<AnalysisProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        bool rate = (options.Rating || options.Similarity) && analyzer != null;
        if (!Directory.Exists(root))
            return new AnalysisResult(false, 0, 0, 0, 0, 0, 0, 0, 0, 0, $"Ordner nicht gefunden: {root}");

        List<FileInfo> files;
        try
        {
            files = ArchiveLayout.EnumerateFiles(root).Where(f => MediaFiles.IsMedia(f.Name, options.IncludeVideos)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new AnalysisResult(false, 0, 0, 0, 0, 0, 0, 0, 0, 0, $"Ordner kann nicht gelesen werden: {ex.Message}");
        }

        // what the index knows: stamp (size, date) and content key of every file
        var known = index.Pictures().ToDictionary(p => p.RelativePath, StringComparer.OrdinalIgnoreCase);
        var rated = new ConcurrentDictionary<(string, long), byte>(
            (rate ? index.RatedContents(QualityModels.Version, withSimilarity: options.Similarity) : []).Select(k => KeyValuePair.Create(k, (byte)0)));

        var records = new ConcurrentQueue<PhotoRecord>();
        var crcs = new ConcurrentQueue<(string, string)>();
        var scans = new ConcurrentQueue<QualityScan>();
        var seen = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var queueGate = new object(); // a file's record, content key and rating are queued and taken together
        var writeGate = new object();
        var geoGate = new object();
        int done = 0, read = 0, unchanged = 0, newlyRated = 0, already = 0, unreadable = 0, failed = 0, placed = 0;
        long lastReport = 0;

        void Flush(bool force)
        {
            if (!force && records.Count + scans.Count < BatchSize) return;
            List<PhotoRecord> r; List<(string, string)> c; List<QualityScan> q;
            lock (queueGate) (r, c, q) = (Drain(records), Drain(crcs), Drain(scans));
            lock (writeGate)
            {
                index.Upsert(r);        // first: writing a changed file's record clears its old content key
                index.SetCrcs(c);
                index.SaveQualityScans(q, QualityModels.Version);
            }
        }

        void Commit(PhotoRecord? record, string relative, string? crc, QualityScan? scan)
        {
            if (record == null && crc == null && scan == null) return;
            lock (queueGate)
            {
                if (record != null) records.Enqueue(record);
                if (crc != null) crcs.Enqueue((relative, crc));
                if (scan != null) scans.Enqueue(scan);
            }
        }

        void Report(string? current, bool force = false)
        {
            if (progress == null) return;
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref lastReport);
            if (!force && (now - last < 150 || Interlocked.CompareExchange(ref lastReport, now, last) != last)) return;
            progress(new AnalysisProgress(files.Count, done, read, newlyRated, current));
        }

        var parallel = new ParallelOptions
        {
            MaxDegreeOfParallelism = parallelism > 0 ? parallelism : QualityIndexer.DefaultParallelism,
            CancellationToken = ct,
        };

        try
        {
            Parallel.ForEach(files, parallel, file =>
            {
                var relative = Path.GetRelativePath(root, file.FullName);
                seen.TryAdd(relative, 0);
                try
                {
                    Analyze(file, relative);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Interlocked.Increment(ref failed); // locked or vanished: tried again next run
                    log?.Invoke($"Kann {relative} nicht lesen: {ex.Message}");
                }
                Interlocked.Increment(ref done);
                Flush(force: false);
                Report(relative);
            });
        }
        catch (OperationCanceledException)
        {
            Flush(force: true);
            crcIndex?.Save();
            Report(null, force: true);
            return new AnalysisResult(false, done, read, unchanged, newlyRated, already, unreadable, failed, 0, placed, "Abgebrochen");
        }

        void Analyze(FileInfo file, string relative)
        {
            file.Refresh();
            var modified = file.LastWriteTimeUtc;
            known.TryGetValue(relative, out var entry);
            bool isUnchanged = entry != null && entry.Size == file.Length && entry.ModifiedTicks == modified.Ticks;

            // new and changed files are always read (all with RereadAll): a picture rated without being in the
            // index could not be shown; with rating alone its metadata comes from the bytes read for the rating
            bool canRate = rate && MediaFiles.IsPicture(relative);
            bool needsMeta = (options.TimeAndPlace || canRate) && !isUnchanged
                             || options.TimeAndPlace && options.RereadAll;
            string? key = isUnchanged ? entry!.Crc : null;
            if (key == null && canRate && crcIndex != null && crcIndex.TryGet(relative, file.Length, modified, out var cached))
                key = cached; // stored after the file's record: writing a changed file's record clears its old key
            bool needsRating = canRate && (key == null || !rated.ContainsKey((key, file.Length)));

            if (!needsMeta && !needsRating)
            {
                Commit(null, relative, key != entry?.Crc ? key : null, null);
                Interlocked.Increment(ref unchanged);
                if (canRate) Interlocked.Increment(ref already);
                return;
            }

            // the rating needs the whole file; the metadata then comes from the same bytes
            byte[]? content = needsRating ? File.ReadAllBytes(file.FullName) : null;

            PhotoRecord? record = null;
            if (needsMeta)
            {
                var meta = PhotoMetadataReader.Read(file.FullName, content: content);
                GeoPlace? place = null;
                if (meta.Latitude is { } lat && meta.Longitude is { } lon && geocoder != null)
                {
                    lock (geoGate) place = geocoder.Lookup(lat, lon);
                    if (place != null) Interlocked.Increment(ref placed);
                }
                record = new PhotoRecord(relative, file.Length, modified, meta.Taken, meta.Source,
                    meta.Latitude, meta.Longitude, place, meta.Details);
                Interlocked.Increment(ref read);
            }
            else Interlocked.Increment(ref unchanged);

            if (content == null)
            {
                Commit(record, relative, record != null || key != entry?.Crc ? key : null, null);
                return;
            }
            if (key == null)
            {
                key = CrcIndex.Format(Crc32.HashToUInt32(content));
                crcIndex?.Set(relative, file.Length, modified, key);
            }
            if (!rated.TryAdd((key, file.Length), 0))
            {
                Interlocked.Increment(ref already); // a copy of a picture rated before or just now
                Commit(record, relative, key, null);
                return;
            }

            Report(relative, force: true);
            QualityScan scan;
            try
            {
                scan = new QualityScan(key, file.Length, analyzer!.Analyze(content));
                Interlocked.Increment(ref newlyRated);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // cannot be decoded (e.g. HEIC without the Windows codec, broken file): remembered, not retried
                Interlocked.Increment(ref unreadable);
                log?.Invoke($"Kein Bild lesbar in {relative}: {ex.Message}");
                scan = new QualityScan(key, file.Length, null);
            }
            Commit(record, relative, key, scan);
        }

        Flush(force: true);
        crcIndex?.Save();

        int removed = 0;
        if (options.TimeAndPlace)
        {
            removed = index.RemoveAllExcept(seen.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
            if (geocoder != null) placed += PhotoIndexer.AssignPlaces(index, geocoder, ct);
        }
        Report(null, force: true);
        return new AnalysisResult(true, done, read, unchanged, newlyRated, already, unreadable, failed, removed, placed);
    }

    private static List<T> Drain<T>(ConcurrentQueue<T> queue)
    {
        var list = new List<T>();
        while (queue.TryDequeue(out var item)) list.Add(item);
        return list;
    }
}
