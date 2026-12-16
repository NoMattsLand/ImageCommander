using ImageCommander.Logic.Devices;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Infrastructure;

namespace ImageCommander.Logic.Import;

public sealed class FolderImportOptions
{
    public required string SourceFolder { get; init; }
    public required string DestinationRoot { get; init; }
    public bool IncludeVideos { get; init; }

    /// <summary>CRC index of the archive. When set, pictures whose content is already in the archive under another
    /// name are not copied again.</summary>
    public CrcIndex? CrcIndex { get; init; }
}

/// <summary><paramref name="ArchivePaths"/>: every picture of the folder as it is now in the archive (relative to the
/// archive), copied or found there already, in the order of the folder; used to fill an album.</summary>
public sealed record FolderImportResult(
    ImportOutcome Outcome,
    int FilesFound,
    int FilesCopied,
    int FilesAlreadyPresent,
    int FilesFailed,
    long BytesCopied,
    IReadOnlyList<string> ArchivePaths,
    string? Error = null);

/// <summary>
/// Copies the pictures of a folder on the PC (with its subfolders) into <c>DestinationRoot\Photos\&lt;year&gt;\</c>, like the
/// phone sync: the year comes from the file name or the file date, pictures already in the archive are not copied
/// again, and each copy goes through a hidden temporary file. Nothing is changed in the source folder.
/// </summary>
public sealed class FolderImporter
{
    /// <summary>Free space to keep on the destination drive.</summary>
    public long ReserveBytes { get; init; } = 200L * 1024 * 1024;

    private const int ChunkSize = 1024 * 1024;

    /// <summary>Why <paramref name="source"/> cannot be imported into <paramref name="destinationRoot"/>, or null.
    /// The archive itself and its subfolders are refused: their pictures are already in it.</summary>
    public static string? CheckSource(string source, string destinationRoot)
    {
        if (string.IsNullOrWhiteSpace(source)) return "Kein Ordner gewählt.";
        if (!Directory.Exists(source)) return $"Den Ordner {source} gibt es nicht.";
        if (string.IsNullOrWhiteSpace(destinationRoot)) return null;
        if (IsSameOrInside(source, destinationRoot))
            return $"{source} ist der Zielordner oder ein Unterordner davon; diese Bilder sind schon im Archiv.";
        return null;
    }

    /// <summary>True if <paramref name="path"/> is <paramref name="folder"/> or lies inside it.</summary>
    public static bool IsSameOrInside(string path, string folder)
    {
        var p = Normalize(path);
        var f = Normalize(folder);
        return p.Equals(f, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public FolderImportResult Run(FolderImportOptions options, Action<ImportProgress>? progress = null,
        Action<string>? log = null, CancellationToken ct = default)
    {
        var state = new RunState(progress);
        if (CheckSource(options.SourceFolder, options.DestinationRoot) is { } refused)
            return state.Result(ImportOutcome.DestinationError, refused);

        try
        {
            try { Directory.CreateDirectory(options.DestinationRoot); }
            catch (Exception ex) { return state.Result(ImportOutcome.DestinationError, $"Zielordner nicht verfügbar: {ex.Message}"); }
            PhoneImporter.CleanUpStalePartials(options.DestinationRoot, log);

            state.Report(ImportPhase.Scanning, null, force: true);
            var files = Scan(options, log, ct);
            state.Total = files.Count;
            state.BytesTotal = files.Sum(f => f.Length);
            log?.Invoke(files.Count == 0
                ? $"Keine Bilder in {options.SourceFolder}."
                : $"{files.Count} Datei(en) in {options.SourceFolder} ({PhoneImporter.FormatBytes(state.BytesTotal)}).");

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                state.Report(ImportPhase.Copying, file.Name, force: true);
                var bytesBefore = state.BytesDone;
                if (ImportOne(file, options, state, log, ct) is { } stop)
                    return state.Result(ImportOutcome.DestinationError, stop);
                state.Processed++;
                state.BytesDone = bytesBefore + file.Length;
            }

            return state.Result(state.Failed > 0 ? ImportOutcome.CompletedWithErrors : ImportOutcome.Completed,
                state.Failed > 0 ? $"{state.Failed} Datei(en) konnten nicht gelesen werden." : null);
        }
        catch (OperationCanceledException)
        {
            return state.Result(ImportOutcome.Cancelled, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return state.Result(ImportOutcome.CompletedWithErrors, $"Der Ordner kann nicht gelesen werden: {ex.Message}");
        }
        finally
        {
            try { options.CrcIndex?.Save(); }
            catch (Exception ex) { log?.Invoke($"CRC-Index konnte nicht gespeichert werden: {ex.Message}"); }
        }
    }

    /// <summary>Pictures (and videos, if wanted) of the folder and its subfolders, without hidden files and without
    /// the archive, should it lie inside the folder.</summary>
    private static List<FileInfo> Scan(FolderImportOptions options, Action<string>? log, CancellationToken ct)
    {
        var result = new List<FileInfo>();
        var enumeration = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(options.SourceFolder));
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            if (IsSameOrInside(dir.FullName, options.DestinationRoot))
            {
                log?.Invoke($"Übersprungen, das ist das Archiv: {dir.FullName}");
                continue;
            }
            foreach (var sub in dir.EnumerateDirectories("*", enumeration)) pending.Push(sub);
            foreach (var file in dir.EnumerateFiles("*", enumeration))
                if (MediaFiles.IsMedia(file.Name, options.IncludeVideos)) result.Add(file);
        }
        return result
            .OrderBy(f => Path.GetRelativePath(options.SourceFolder, f.FullName), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Copies one file. Returns null to go on, or the error that stops the whole run.</summary>
    private string? ImportOne(FileInfo file, FolderImportOptions options, RunState state, Action<string>? log, CancellationToken ct)
    {
        var root = options.DestinationRoot;
        var year = YearResolver.Resolve(file.Name, file.LastWriteTime);
        var yearDir = ArchiveLayout.YearFolder(root, year);
        var asPhoneFile = new PhoneFile(file.FullName, file.Name, file.Length, file.LastWriteTime);

        string crc;
        try { crc = CrcIndex.ComputeCrc(file.FullName, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Kann {file.FullName} nicht lesen: {ex.Message}");
            state.Failed++;
            return null;
        }

        try
        {
            Directory.CreateDirectory(yearDir);
            lock (PhoneImporter.DestinationGate)
            {
                if (FindInArchive(yearDir, asPhoneFile, crc, options.CrcIndex, root) is { } existing)
                {
                    state.Present(existing);
                    log?.Invoke($"Schon im Archiv: {file.Name} ({existing})");
                    return null;
                }
            }
            PhoneImporter.EnsureFreeSpace(yearDir, file.Length, ReserveBytes);
        }
        catch (DestinationException ex) { return ex.Message; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Kann nicht nach {yearDir} schreiben: {ex.Message}";
        }

        var partial = Path.Combine(yearDir, $".{Guid.NewGuid():N}{PhoneImporter.PartialExtension}");
        long copied = 0;
        try
        {
            copied = CopyToPartial(file, partial, state, ct);
            TrySetTimes(partial, file.LastWriteTime, file.CreationTime);

            string finalPath;
            lock (PhoneImporter.DestinationGate)
            {
                if (FindInArchive(yearDir, asPhoneFile, crc, options.CrcIndex, root) is { } existing)
                {
                    // a phone sync running at the same time just brought the same picture
                    DeleteQuietly(partial);
                    state.Present(existing);
                    return null;
                }
                finalPath = PhoneImporter.FreeName(yearDir, file.Name);
                File.Move(partial, finalPath);
                File.SetAttributes(finalPath, File.GetAttributes(finalPath) & ~FileAttributes.Hidden);
            }

            var relative = Path.GetRelativePath(root, finalPath);
            if (options.CrcIndex is { } index)
            {
                var info = new FileInfo(finalPath);
                index.Set(Path.GetRelativePath(index.Root, finalPath), info.Length, info.LastWriteTimeUtc, crc);
            }
            state.Copied++;
            state.BytesCopied += copied;
            state.Paths.Add(relative);
            log?.Invoke($"Kopiert: {file.Name} -> {relative}");
            return null;
        }
        catch (OperationCanceledException)
        {
            DeleteQuietly(partial);
            state.BytesDone -= copied;
            throw;
        }
        catch (SourceException ex)
        {
            DeleteQuietly(partial);
            state.BytesDone -= copied;
            log?.Invoke($"Kann {file.FullName} nicht lesen: {ex.Message}");
            state.Failed++;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeleteQuietly(partial);
            return $"Kann {file.Name} nicht nach {yearDir} schreiben: {ex.Message}";
        }
    }

    /// <summary>The archive path (relative) of this picture if the archive already has it: same name and size in the
    /// year folder, or the same content anywhere (as far as the CRC index knows).</summary>
    private static string? FindInArchive(string yearDir, PhoneFile file, string crc, CrcIndex? index, string root)
    {
        if (PhoneImporter.FindSameFile(yearDir, file, index) is { } same)
            return Path.GetRelativePath(root, same);
        if (index?.FindByContent(crc, file.Length) is { Count: > 0 } byContent)
            return Path.GetRelativePath(root, Path.Combine(index.Root, byContent[0]));
        return null;
    }

    private static long CopyToPartial(FileInfo file, string partial, RunState state, CancellationToken ct)
    {
        FileStream source;
        try { source = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new SourceException(ex.Message, ex); }

        using (source)
        {
            FileStream target;
            try
            {
                target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, ChunkSize);
                File.SetAttributes(partial, FileAttributes.Hidden);
            }
            catch (Exception ex) { throw new DestinationException($"Kann keine Datei in {Path.GetDirectoryName(partial)} anlegen: {ex.Message}", ex); }

            using (target)
            {
                var buffer = new byte[ChunkSize];
                long total = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int read;
                    try { read = source.Read(buffer, 0, buffer.Length); }
                    catch (IOException ex) { throw new SourceException(ex.Message, ex); }
                    if (read <= 0) break;
                    target.Write(buffer, 0, read);
                    total += read;
                    state.BytesDone += read;
                    state.Report(ImportPhase.Copying, file.Name);
                }
                target.Flush(flushToDisk: true);
                return total;
            }
        }
    }

    private static void TrySetTimes(string path, DateTime modified, DateTime created)
    {
        try { File.SetLastWriteTime(path, modified); File.SetCreationTime(path, created); } catch { }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        catch { }
    }

    private sealed class RunState(Action<ImportProgress>? progress)
    {
        public int Total, Processed, Copied, AlreadyPresent, Failed;
        public long BytesTotal, BytesDone, BytesCopied;
        public readonly List<string> Paths = new();
        private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
        private long _lastReport;

        public void Present(string relativePath)
        {
            AlreadyPresent++;
            Paths.Add(relativePath);
        }

        public void Report(ImportPhase phase, string? current, bool force = false)
        {
            if (progress == null) return;
            var now = Environment.TickCount64;
            if (!force && now - _lastReport < 150) return;
            _lastReport = now;
            progress(new ImportProgress(phase, Total, Processed, Copied, AlreadyPresent, Failed,
                BytesTotal, Math.Clamp(BytesDone, 0, Math.Max(BytesTotal, 0)), current));
        }

        public FolderImportResult Result(ImportOutcome outcome, string? error)
        {
            Report(ImportPhase.Finished, null, force: true);
            var paths = Paths.Where(_seen.Add).ToList(); // two identical files of the folder are one archive picture
            return new FolderImportResult(outcome, Total, Copied, AlreadyPresent, Failed, BytesCopied, paths, error);
        }
    }
}
