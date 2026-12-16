using System.IO.Hashing;
using ImageCommander.Logic.Devices;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Infrastructure;

namespace ImageCommander.Logic.Import;

public sealed class ImportOptions
{
    public required string DestinationRoot { get; init; }
    public bool IncludeVideos { get; init; }
    public bool IncludeWhatsAppSent { get; init; }

    /// <summary>CRC index of the archive. When set, known duplicates and pictures whose content is
    /// already in the archive under another name are not copied again.</summary>
    public CrcIndex? CrcIndex { get; init; }
}

public enum ImportPhase { Scanning, Copying, Finished }

public enum ImportOutcome
{
    /// <summary>Everything new was copied.</summary>
    Completed,
    /// <summary>Done, but some files could not be read from the phone; they are retried next time.</summary>
    CompletedWithErrors,
    Cancelled,
    /// <summary>The phone went away (cable pulled, USB mode changed). Next connection continues where this stopped.</summary>
    DeviceDisconnected,
    /// <summary>The phone shows no storage: locked, or USB mode is not "File transfer".</summary>
    NoStorage,
    /// <summary>The destination folder could not be written (missing drive, disk full, access denied).</summary>
    DestinationError,
}

public sealed record ImportProgress(
    ImportPhase Phase,
    int FilesTotal,
    int FilesProcessed,
    int FilesCopied,
    int FilesAlreadyPresent,
    int FilesFailed,
    long BytesTotal,
    long BytesCopied,
    string? CurrentFile);

public sealed record ImportResult(
    ImportOutcome Outcome,
    int FilesFound,
    int FilesCopied,
    int FilesAlreadyPresent,
    int FilesFailed,
    long BytesCopied,
    string? Error = null);

/// <summary>
/// Copies new pictures from a phone into <c>DestinationRoot\Photos\&lt;year&gt;\</c>.
/// Each file is written to a hidden temporary file next to its target, checked for the expected size and
/// only then renamed to its real name and recorded in the ledger. An interrupted copy therefore never
/// leaves a half written picture in the archive, and the file is simply copied again next time.
/// </summary>
public sealed class PhoneImporter
{
    public const string PartialExtension = ".icpartial";

    /// <summary>Two phones can import at the same time into the same year folders.</summary>
    internal static readonly object DestinationGate = new();

    /// <summary>A read from the phone that makes no progress for this long counts as a lost connection.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Attempts per file before it is given up for this session.</summary>
    public int MaxAttempts { get; init; } = 3;

    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Free space to keep on the destination drive.</summary>
    public long ReserveBytes { get; init; } = 200L * 1024 * 1024;

    private const int ChunkSize = 1024 * 1024;

    public ImportResult Run(
        IPhoneConnection phone,
        ImportOptions options,
        ImportLedger ledger,
        Action<ImportProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var state = new RunState(progress);
        try
        {
            if (!Directory.Exists(options.DestinationRoot))
            {
                try { Directory.CreateDirectory(options.DestinationRoot); }
                catch (Exception ex) { return state.Result(ImportOutcome.DestinationError, $"Destination folder not available: {ex.Message}"); }
            }
            CleanUpStalePartials(options.DestinationRoot, log);

            state.Report(ImportPhase.Scanning, null, force: true);
            List<Candidate> candidates;
            try
            {
                var roots = WithTimeout(phone.GetStorageRoots, ct);
                if (roots.Count == 0)
                    return state.Result(ImportOutcome.NoStorage, "The phone shows no storage. Unlock it and choose \"File transfer\" in the USB notification.");
                candidates = Scan(phone, roots, options, ledger, log, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return state.Result(PhoneLost(phone, ct) ? ImportOutcome.DeviceDisconnected : ImportOutcome.CompletedWithErrors,
                    $"Reading the phone's folders failed: {ex.Message}");
            }

            state.Total = candidates.Count;
            state.BytesTotal = candidates.Sum(c => c.File.Length);
            log?.Invoke(candidates.Count == 0
                ? "No new pictures on the phone."
                : $"{candidates.Count} new file(s) found ({FormatBytes(state.BytesTotal)}).");

            foreach (var c in candidates)
            {
                ct.ThrowIfCancellationRequested();
                state.Report(ImportPhase.Copying, c.File.Name, force: true);

                var bytesBefore = state.BytesDone;
                var outcome = ImportOne(phone, c, options, ledger, state, log, ct);
                if (outcome is { } stop)
                    return state.Result(stop.Outcome, stop.Error);
                state.Processed++;
                state.BytesDone = bytesBefore + c.File.Length; // skipped and failed files count as done too
            }

            return state.Result(state.Failed > 0 ? ImportOutcome.CompletedWithErrors : ImportOutcome.Completed,
                state.Failed > 0 ? $"{state.Failed} file(s) could not be copied; they will be retried next time." : null);
        }
        catch (OperationCanceledException)
        {
            return state.Result(ImportOutcome.Cancelled, null);
        }
        finally
        {
            try { options.CrcIndex?.Save(); }
            catch (Exception ex) { log?.Invoke($"Could not save the CRC index: {ex.Message}"); }
        }
    }

    private sealed record Candidate(PhoneFile File, string RelativePath, PhoneSource Source);

    private List<Candidate> Scan(IPhoneConnection phone, IReadOnlyList<string> roots, ImportOptions options,
        ImportLedger ledger, Action<string>? log, CancellationToken ct)
    {
        var result = new List<Candidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int known = 0;

        foreach (var root in roots)
        {
            foreach (var source in PhoneSources.Get(options))
            {
                var dir = PhonePath.Combine(root, source.RelativePath);
                if (!WithTimeout(() => phone.DirectoryExists(dir), ct)) continue;

                int before = result.Count;
                var pending = new Stack<string>();
                pending.Push(dir);
                while (pending.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var current = pending.Pop();
                    foreach (var sub in WithTimeout(() => phone.GetDirectories(current).ToList(), ct))
                        if (!PhoneSources.IsSkippedFolder(PhonePath.GetName(sub), source, options))
                            pending.Push(sub);

                    foreach (var file in WithTimeout(() => phone.GetFiles(current).ToList(), ct))
                    {
                        if (!PhoneSources.IsWanted(file.Name, options) || !seen.Add(file.FullPath)) continue;
                        var relative = file.FullPath[root.TrimEnd(PhonePath.Separator).Length..].TrimStart(PhonePath.Separator);
                        if (ledger.Contains(relative, file.Length)) { known++; continue; }
                        result.Add(new Candidate(file, relative, source));
                    }
                }
                log?.Invoke($"{source.Label}: {result.Count - before} new in {dir}");
            }
        }

        if (known > 0) log?.Invoke($"{known} file(s) were imported earlier and are skipped.");
        return result.OrderBy(c => c.File.Modified ?? DateTime.MaxValue).ThenBy(c => c.File.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private sealed record Stop(ImportOutcome Outcome, string? Error);

    /// <summary>Copies one file. Returns null to go on with the next file, or why the whole run has to stop.</summary>
    private Stop? ImportOne(IPhoneConnection phone, Candidate c, ImportOptions options, ImportLedger ledger,
        RunState state, Action<string>? log, CancellationToken ct)
    {
        var file = c.File;
        var year = YearResolver.Resolve(file.Name, file.Modified);
        var yearDir = ArchiveLayout.YearFolder(options.DestinationRoot, year);

        try
        {
            Directory.CreateDirectory(yearDir);
            lock (DestinationGate)
            {
                if (FindSameFile(yearDir, file, options.CrcIndex) is { } existing)
                {
                    ledger.Add(c.RelativePath, file.Length);
                    state.AlreadyPresent++;
                    log?.Invoke($"Already in archive: {Path.GetFileName(existing)} ({year})");
                    return null;
                }
                if (options.CrcIndex?.FindGroupFor(file.Name, file.Length) is { } group)
                {
                    ledger.Add(c.RelativePath, file.Length);
                    state.AlreadyPresent++;
                    log?.Invoke($"Known duplicate, not copied: {file.Name} (same as {string.Join(", ", group.Files)})");
                    return null;
                }
            }
            EnsureFreeSpace(yearDir, file.Length);
        }
        catch (DestinationException ex) { return new Stop(ImportOutcome.DestinationError, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Stop(ImportOutcome.DestinationError, $"Cannot write to {yearDir}: {ex.Message}");
        }

        for (int attempt = 1; ; attempt++)
        {
            var partial = Path.Combine(yearDir, $".{Guid.NewGuid():N}{PartialExtension}");
            long copied = 0;
            try
            {
                (copied, var crc) = CopyToPartial(phone, file, partial, state, ct);
                if (file.Length > 0 && copied != file.Length)
                    throw new SourceException($"transfer incomplete ({copied} of {file.Length} bytes)");

                if (file.Modified is { } modified)
                    TrySetTimes(partial, modified);

                string finalPath;
                lock (DestinationGate)
                {
                    if (FindSameFile(yearDir, file, options.CrcIndex) is { } existing)
                    {
                        // The other phone just imported the same picture.
                        DeleteQuietly(partial);
                        ledger.Add(c.RelativePath, file.Length);
                        state.AlreadyPresent++;
                        return null;
                    }
                    if (options.CrcIndex is { } index && index.FindByContent(crc, copied) is { Count: > 0 } same)
                    {
                        // Same picture is already in the archive under another name: remember both names, keep one copy.
                        DeleteQuietly(partial);
                        index.RecordDuplicate(crc, copied, [.. same, ArchiveLayout.YearRelativePath(year, file.Name)]);
                        ledger.Add(c.RelativePath, file.Length);
                        state.AlreadyPresent++;
                        log?.Invoke($"Same picture already in archive as {same[0]}, not copied: {file.Name}");
                        return null;
                    }
                    finalPath = FreeName(yearDir, file.Name);
                    File.Move(partial, finalPath);
                    // The partial file was hidden; the rename keeps that, and hidden pictures are skipped by
                    // Explorer and every archive scan (time/place, faces, duplicates, orientation).
                    File.SetAttributes(finalPath, File.GetAttributes(finalPath) & ~FileAttributes.Hidden);
                }

                if (options.CrcIndex is { } idx)
                {
                    var info = new FileInfo(finalPath);
                    idx.Set(Path.GetRelativePath(idx.Root, finalPath), info.Length, info.LastWriteTimeUtc, crc);
                }

                ledger.Add(c.RelativePath, file.Length);
                state.Copied++;
                state.BytesCopied += copied;
                log?.Invoke($"Copied {c.Source.Label}: {file.Name} -> {year}\\{Path.GetFileName(finalPath)}");
                return null;
            }
            catch (OperationCanceledException)
            {
                DeleteQuietly(partial);
                state.BytesDone -= copied;
                throw;
            }
            catch (DestinationException ex)
            {
                DeleteQuietly(partial);
                return new Stop(ImportOutcome.DestinationError, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !(ex is SourceException))
            {
                // Errors while renaming into place are destination errors.
                DeleteQuietly(partial);
                return new Stop(ImportOutcome.DestinationError, $"Cannot write {file.Name} to {yearDir}: {ex.Message}");
            }
            catch (Exception ex)
            {
                DeleteQuietly(partial);
                state.BytesDone -= copied;
                var reason = ex is SourceException se ? se.Message : ex.Message;

                if (PhoneLost(phone, ct))
                {
                    log?.Invoke($"Connection to the phone lost while copying {file.Name}: {reason}");
                    return new Stop(ImportOutcome.DeviceDisconnected, "The phone was disconnected. The import continues when it is connected again.");
                }
                if (attempt >= MaxAttempts)
                {
                    log?.Invoke($"Giving up on {file.Name} after {attempt} attempts: {reason}");
                    state.Failed++;
                    return null;
                }
                log?.Invoke($"Retrying {file.Name} ({attempt}/{MaxAttempts}): {reason}");
                if (ct.WaitHandle.WaitOne(RetryDelay)) ct.ThrowIfCancellationRequested();
            }
        }
    }

    /// <summary>Returns the number of bytes copied and their CRC32. Throws <see cref="SourceException"/> for phone errors
    /// and <see cref="DestinationException"/> for disk errors.</summary>
    private (long Copied, string Crc) CopyToPartial(IPhoneConnection phone, PhoneFile file, string partial, RunState state, CancellationToken ct)
    {
        Stream source;
        try { source = WithTimeout(() => phone.OpenRead(file), ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { throw new SourceException($"cannot open on phone: {ex.Message}", ex); }

        FileStream target;
        try
        {
            target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, ChunkSize);
            File.SetAttributes(partial, FileAttributes.Hidden);
        }
        catch (Exception ex) { DisposeQuietly(source); throw new DestinationException($"Cannot create file in {Path.GetDirectoryName(partial)}: {ex.Message}", ex); }

        long total = 0;
        var crc = new Crc32();
        try
        {
            var buffer = new byte[ChunkSize];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read;
                try { read = WithTimeout(() => source.Read(buffer, 0, buffer.Length), ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { throw new SourceException($"read failed: {ex.Message}", ex); }
                if (read <= 0) break;

                try { target.Write(buffer, 0, read); }
                catch (Exception ex) { throw new DestinationException($"Writing {file.Name} failed: {ex.Message}", ex); }

                crc.Append(buffer.AsSpan(0, read));
                total += read;
                state.BytesDone += read;
                state.Report(ImportPhase.Copying, file.Name);
            }

            try { target.Flush(flushToDisk: true); }
            catch (Exception ex) { throw new DestinationException($"Writing {file.Name} failed: {ex.Message}", ex); }
            return (total, CrcIndex.Format(crc.GetCurrentHashAsUInt32()));
        }
        finally
        {
            DisposeQuietly(target);
            // A stalled read may still own the stream; disposing it from here is best effort.
            DisposeQuietly(source);
        }
    }

    /// <summary>A file in the year folder with the same name (or the same name with a " (n)" suffix) and size,
    /// or one that had this size before the app rewrote it (e.g. turned it upright).</summary>
    internal static string? FindSameFile(string yearDir, PhoneFile file, CrcIndex? index = null)
    {
        foreach (var candidate in NameVariants(file.Name).Take(50))
        {
            var path = Path.Combine(yearDir, candidate);
            var info = new FileInfo(path);
            if (!info.Exists) return null; // variants are used in order; the first gap ends the chain
            if (file.Length <= 0 || info.Length == file.Length) return path;
            if (index != null && index.OriginalSizeOf(Path.GetRelativePath(index.Root, path)) == file.Length) return path;
        }
        return null;
    }

    /// <summary>The file name, or "name (1).jpg", "name (2).jpg" ... if taken by a different picture
    /// (WhatsApp numbers its pictures per day, so two phones produce the same names).</summary>
    internal static string FreeName(string yearDir, string fileName)
    {
        foreach (var candidate in NameVariants(fileName))
        {
            var path = Path.Combine(yearDir, candidate);
            if (!File.Exists(path)) return path;
        }
        throw new InvalidOperationException("unreachable");
    }

    private static IEnumerable<string> NameVariants(string fileName)
    {
        yield return fileName;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 1; ; i++) yield return $"{stem} ({i}){ext}";
    }

    private void EnsureFreeSpace(string dir, long needed) => EnsureFreeSpace(dir, needed, ReserveBytes);

    internal static void EnsureFreeSpace(string dir, long needed, long reserveBytes)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(dir));
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return; // network share: let the write fail if full
        var drive = new DriveInfo(root);
        if (drive.AvailableFreeSpace < needed + reserveBytes)
            throw new DestinationException($"Drive {drive.Name} is full ({FormatBytes(drive.AvailableFreeSpace)} free).");
    }

    private bool PhoneLost(IPhoneConnection phone, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try { return !WithTimeout(phone.IsAlive, ct); }
        catch (OperationCanceledException) { throw; }
        catch { return true; }
    }

    /// <summary>Runs a phone call on a worker thread so that a call hanging on a vanished device
    /// cannot block the import forever.</summary>
    private T WithTimeout<T>(Func<T> call, CancellationToken ct)
    {
        var task = Task.Run(call);
        try
        {
            if (!task.Wait(StallTimeout, ct))
                throw new SourceException($"the phone did not respond for {StallTimeout.TotalSeconds:0} seconds");
        }
        catch (AggregateException ae) when (ae.InnerExceptions.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ae.InnerException!).Throw();
        }
        return task.Result;
    }

    internal static void CleanUpStalePartials(string root, Action<string>? log)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "*" + PartialExtension, SearchOption.AllDirectories))
            {
                // Leave files another running import is still writing.
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromMinutes(10))
                {
                    DeleteQuietly(path);
                    log?.Invoke($"Removed leftover from an interrupted copy: {path}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TrySetTimes(string path, DateTime time)
    {
        try { File.SetLastWriteTime(path, time); File.SetCreationTime(path, time); } catch { }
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

    private static void DisposeQuietly(IDisposable d)
    {
        try { d.Dispose(); } catch { }
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} B",
    };

    private sealed class RunState(Action<ImportProgress>? progress)
    {
        public int Total, Processed, Copied, AlreadyPresent, Failed;
        public long BytesTotal, BytesDone, BytesCopied;
        private long _lastReport;

        public void Report(ImportPhase phase, string? current, bool force = false)
        {
            if (progress == null) return;
            var now = Environment.TickCount64;
            if (!force && now - _lastReport < 150) return;
            _lastReport = now;
            progress(new ImportProgress(phase, Total, Processed, Copied, AlreadyPresent, Failed,
                BytesTotal, Math.Clamp(BytesDone, 0, Math.Max(BytesTotal, 0)), current));
        }

        public ImportResult Result(ImportOutcome outcome, string? error)
        {
            Report(ImportPhase.Finished, null, force: true);
            return new ImportResult(outcome, Total, Copied, AlreadyPresent, Failed, BytesCopied, error);
        }
    }
}

/// <summary>Reading from the phone failed.</summary>
public sealed class SourceException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>Writing to the archive failed; no point in continuing with other files.</summary>
public sealed class DestinationException(string message, Exception? inner = null) : IOException(message, inner);
