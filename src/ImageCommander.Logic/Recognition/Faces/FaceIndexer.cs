using System.Collections.Concurrent;
using System.IO.Hashing;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Import;

namespace ImageCommander.Logic.Recognition.Faces;

public sealed record FaceScanProgress(int Total, int Done, int Scanned, int Faces, string? CurrentFile);

public sealed record FaceScanResult(
    bool Completed,
    int Pictures,
    int Scanned,
    int AlreadyScanned,
    int Faces,
    int Unreadable,
    int Failed,
    string? Error = null);

/// <summary>Finds the faces of every picture in <see cref="PhotoIndex"/> that has not been scanned yet.
/// Pictures are identified by content (CRC32 and size), so moved, renamed or copied pictures are not scanned again.
/// Runs several pictures in parallel and can be cancelled at any time; finished pictures are kept.</summary>
public static class FaceIndexer
{
    private const int BatchSize = 50;

    public static int DefaultParallelism => Math.Clamp(Environment.ProcessorCount * 3 / 4, 1, 8);

    public static FaceScanResult Run(
        PhotoIndex index,
        string root,
        IFaceAnalyzer analyzer,
        CrcIndex? crcIndex = null,
        int parallelism = 0,
        Action<FaceScanProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var pictures = index.Pictures().Where(p => MediaFiles.IsPicture(p.RelativePath)).ToList();
        var scanned = new ConcurrentDictionary<(string, long), byte>(
            index.ScannedContents(FaceModels.Version).Select(k => KeyValuePair.Create(k, (byte)0)));

        var scans = new ConcurrentQueue<FaceScan>();
        var crcs = new ConcurrentQueue<(string, string)>();
        var writeGate = new object();
        int done = 0, newlyScanned = 0, already = 0, faces = 0, unreadable = 0, failed = 0;
        long lastReport = 0;

        void Flush(bool force)
        {
            if (!force && scans.Count < BatchSize) return;
            lock (writeGate)
            {
                var crcBatch = Drain(crcs);
                var scanBatch = Drain(scans);
                index.SetCrcs(crcBatch);
                index.SaveFaceScans(scanBatch, FaceModels.Version);
            }
        }

        void Report(string? current)
        {
            var now = Environment.TickCount64;
            if (progress == null || now - Interlocked.Read(ref lastReport) < 200) return;
            Interlocked.Exchange(ref lastReport, now);
            progress(new FaceScanProgress(pictures.Count, done, newlyScanned, faces, current));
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
                if (key != null && scanned.ContainsKey((key, picture.Size)))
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
                    if (scanned.ContainsKey((key, picture.Size)))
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

                if (!scanned.TryAdd((key, picture.Size), 0))
                {
                    Interlocked.Increment(ref already); // a copy of a picture scanned before or just now
                    return;
                }

                Report(picture.RelativePath);
                List<FaceResult> found;
                try
                {
                    found = analyzer.Analyze(content);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Cannot be decoded (e.g. HEIC without the Windows codec, broken file): remembered, not retried.
                    Interlocked.Increment(ref unreadable);
                    log?.Invoke($"Kein Bild lesbar in {picture.RelativePath}: {ex.Message}");
                    scans.Enqueue(new FaceScan(key, picture.Size, [], Unreadable: true));
                    Flush(force: false);
                    return;
                }

                scans.Enqueue(new FaceScan(key, picture.Size, found));
                Interlocked.Increment(ref newlyScanned);
                Interlocked.Add(ref faces, found.Count);
                Flush(force: false);
            });
        }
        catch (OperationCanceledException)
        {
            Flush(force: true);
            crcIndex?.Save();
            return new FaceScanResult(false, pictures.Count, newlyScanned, already, faces, unreadable, failed, "Abgebrochen");
        }

        Flush(force: true);
        crcIndex?.Save();
        progress?.Invoke(new FaceScanProgress(pictures.Count, done, newlyScanned, faces, null));
        return new FaceScanResult(true, pictures.Count, newlyScanned, already, faces, unreadable, failed);
    }

    private static List<T> Drain<T>(ConcurrentQueue<T> queue)
    {
        var list = new List<T>();
        while (queue.TryDequeue(out var item)) list.Add(item);
        return list;
    }
}
