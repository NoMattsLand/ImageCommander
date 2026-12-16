using System.Collections.Concurrent;
using System.IO.Hashing;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Import;

namespace ImageCommander.Logic.Recognition.Quality;

public sealed record QualityScanProgress(int Total, int Done, int Rated, string? CurrentFile);

public sealed record QualityScanResult(
    bool Completed,
    int Pictures,
    int Rated,
    int AlreadyRated,
    int Unreadable,
    int Failed,
    string? Error = null);

/// <summary>Rates every picture in <see cref="PhotoIndex"/> that has no rating yet. Like the face scan, pictures are
/// identified by content (CRC32 and size), so moved, renamed or copied pictures are not rated again. Runs several
/// pictures in parallel and can be cancelled at any time; finished ratings are kept.</summary>
public static class QualityIndexer
{
    private const int BatchSize = 50;

    public static int DefaultParallelism => Math.Clamp(Environment.ProcessorCount * 3 / 4, 1, 8);

    public static QualityScanResult Run(
        PhotoIndex index,
        string root,
        IQualityAnalyzer analyzer,
        CrcIndex? crcIndex = null,
        int parallelism = 0,
        Action<QualityScanProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var pictures = index.Pictures().Where(p => MediaFiles.IsPicture(p.RelativePath)).ToList();
        var rated = new ConcurrentDictionary<(string, long), byte>(
            index.RatedContents(QualityModels.Version).Select(k => KeyValuePair.Create(k, (byte)0)));

        var scans = new ConcurrentQueue<QualityScan>();
        var crcs = new ConcurrentQueue<(string, string)>();
        var writeGate = new object();
        int done = 0, newlyRated = 0, already = 0, unreadable = 0, failed = 0;
        long lastReport = 0;

        void Flush(bool force)
        {
            if (!force && scans.Count < BatchSize) return;
            lock (writeGate)
            {
                index.SetCrcs(Drain(crcs));
                index.SaveQualityScans(Drain(scans), QualityModels.Version);
            }
        }

        void Report(string? current)
        {
            var now = Environment.TickCount64;
            if (progress == null || now - Interlocked.Read(ref lastReport) < 200) return;
            Interlocked.Exchange(ref lastReport, now);
            progress(new QualityScanProgress(pictures.Count, done, newlyRated, current));
        }

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = parallelism > 0 ? parallelism : DefaultParallelism,
            CancellationToken = ct,
        };

        try
        {
            Parallel.ForEach(pictures, options, picture =>
            {
                Interlocked.Increment(ref done);
                var key = picture.Crc;
                if (key != null && rated.ContainsKey((key, picture.Size)))
                {
                    Interlocked.Increment(ref already);
                    Report(null);
                    return;
                }

                var modified = new DateTime(picture.ModifiedTicks, DateTimeKind.Utc);
                if (key == null && crcIndex != null && crcIndex.TryGet(picture.RelativePath, picture.Size, modified, out var known))
                {
                    key = known;
                    crcs.Enqueue((picture.RelativePath, key));
                    if (rated.ContainsKey((key, picture.Size)))
                    {
                        Interlocked.Increment(ref already);
                        Report(null);
                        return;
                    }
                }

                byte[] content;
                try
                {
                    content = File.ReadAllBytes(Path.Combine(root, picture.RelativePath));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Interlocked.Increment(ref failed); // gone or locked: next run
                    log?.Invoke($"Kann {picture.RelativePath} nicht lesen: {ex.Message}");
                    return;
                }
                if (content.Length != picture.Size)
                {
                    Interlocked.Increment(ref failed); // changed since "Fotos analysieren": its index entry is out of date
                    return;
                }

                if (key == null)
                {
                    key = CrcIndex.Format(Crc32.HashToUInt32(content));
                    crcs.Enqueue((picture.RelativePath, key));
                    crcIndex?.Set(picture.RelativePath, picture.Size, modified, key);
                }

                if (!rated.TryAdd((key, picture.Size), 0))
                {
                    Interlocked.Increment(ref already); // a copy of a picture rated before or just now
                    return;
                }

                Report(picture.RelativePath);
                QualityResult result;
                try
                {
                    result = analyzer.Analyze(content);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Cannot be decoded (e.g. HEIC without the Windows codec, broken file): remembered, not retried.
                    Interlocked.Increment(ref unreadable);
                    log?.Invoke($"Kein Bild lesbar in {picture.RelativePath}: {ex.Message}");
                    scans.Enqueue(new QualityScan(key, picture.Size, null));
                    Flush(force: false);
                    return;
                }

                scans.Enqueue(new QualityScan(key, picture.Size, result));
                Interlocked.Increment(ref newlyRated);
                Flush(force: false);
            });
        }
        catch (OperationCanceledException)
        {
            Flush(force: true);
            crcIndex?.Save();
            return new QualityScanResult(false, pictures.Count, newlyRated, already, unreadable, failed, "Abgebrochen");
        }

        Flush(force: true);
        crcIndex?.Save();
        progress?.Invoke(new QualityScanProgress(pictures.Count, done, newlyRated, null));
        return new QualityScanResult(true, pictures.Count, newlyRated, already, unreadable, failed);
    }

    private static List<T> Drain<T>(ConcurrentQueue<T> queue)
    {
        var list = new List<T>();
        while (queue.TryDequeue(out var item)) list.Add(item);
        return list;
    }
}
