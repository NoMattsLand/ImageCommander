using ImageCommander.Logic.Infrastructure;
using ImageCommander.Logic.Import;

namespace ImageCommander.Logic.Duplicates;

public sealed record DuplicateScanProgress(int FilesTotal, int FilesDone, int Hashed, int FromCache, long BytesHashed, string? CurrentFile);

public sealed record DuplicateScanResult(
    bool Completed,
    int FilesScanned,
    int Hashed,
    int FromCache,
    int Failed,
    int NewDuplicateGroups,
    IReadOnlyList<DuplicateGroup> Groups,
    string? Error = null);

/// <summary>Finds pictures with identical content in the archive by CRC32. CRCs come from
/// <see cref="CrcIndex"/> when the file is unchanged, so only new or changed files are read.</summary>
public static class DuplicateScanner
{
    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(30);

    /// <param name="recheckAll">Compute every CRC again instead of trusting the cached ones (for files changed
    /// without a new modification time, or a damaged cache).</param>
    public static DuplicateScanResult Scan(
        CrcIndex index,
        bool includeVideos,
        Action<DuplicateScanProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default,
        bool recheckAll = false)
    {
        int hashed = 0, fromCache = 0, failed = 0, done = 0;
        long bytes = 0;

        if (!Directory.Exists(index.Root))
            return new DuplicateScanResult(false, 0, 0, 0, 0, 0, index.Groups, $"Ordner nicht gefunden: {index.Root}");

        List<FileInfo> files;
        try
        {
            files = ArchiveLayout.EnumerateYearFiles(index.Root)
                .Where(f => MediaFiles.IsMedia(f.Name, includeVideos))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DuplicateScanResult(false, 0, 0, 0, 0, 0, index.Groups, $"Ordner kann nicht gelesen werden: {ex.Message}");
        }

        log?.Invoke($"{files.Count} Dateien im Archiv, CRCs im Cache: {index.Count}.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lastSave = DateTime.UtcNow;
        long lastReport = 0;

        void Report(string? current, bool force = false)
        {
            var now = Environment.TickCount64;
            if (progress == null || (!force && now - lastReport < 150)) return;
            lastReport = now;
            progress(new DuplicateScanProgress(files.Count, done, hashed, fromCache, bytes, current));
        }

        try
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(index.Root, file.FullName);
                seen.Add(relative);

                try
                {
                    file.Refresh();
                    var modified = file.LastWriteTimeUtc;
                    bool cached = index.TryGet(relative, file.Length, modified, out var cachedCrc);
                    if (cached && !recheckAll)
                    {
                        fromCache++;
                    }
                    else
                    {
                        Report(relative, force: true);
                        var crc = CrcIndex.ComputeCrc(file.FullName, ct);
                        if (cached && crc != cachedCrc)
                            log?.Invoke($"{relative}: Inhalt geändert ohne neues Änderungsdatum (CRC {cachedCrc} → {crc}).");
                        index.Set(relative, file.Length, modified, crc);
                        hashed++;
                        bytes += file.Length;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    log?.Invoke($"Kann {relative} nicht lesen: {ex.Message}");
                }

                done++;
                Report(relative);

                if (DateTime.UtcNow - lastSave > SaveInterval)
                {
                    TrySave(index, log);
                    lastSave = DateTime.UtcNow;
                }
            }
        }
        catch (OperationCanceledException)
        {
            TrySave(index, log); // keep the CRCs computed so far
            Report(null, force: true);
            return new DuplicateScanResult(false, done, hashed, fromCache, failed, 0, index.Groups, "Abgebrochen");
        }

        int removed = index.RemoveAllExcept(seen);
        if (removed > 0) log?.Invoke($"{removed} nicht mehr vorhandene Dateien aus dem Cache entfernt.");

        int before = index.Groups.Count;
        foreach (var group in index.Snapshot().GroupBy(e => (e.Crc, e.Size)).Where(g => g.Count() > 1))
            index.RecordDuplicate(group.Key.Crc, group.Key.Size, group.Select(e => e.Path));
        var groups = index.Groups;

        string? error = TrySave(index, log);
        Report(null, force: true);
        return new DuplicateScanResult(true, done, hashed, fromCache, failed, groups.Count - before, groups, error);
    }

    private static string? TrySave(CrcIndex index, Action<string>? log)
    {
        try
        {
            index.Save();
            return null;
        }
        catch (Exception ex)
        {
            var message = $"CRC-Datei konnte nicht gespeichert werden: {ex.Message}";
            log?.Invoke(message);
            return message;
        }
    }
}
