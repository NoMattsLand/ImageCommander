using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Import;

namespace ImageCommander.Logic.Tests;

public sealed class DuplicateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ic-tests", Guid.NewGuid().ToString("N"));

    public DuplicateTests() => Directory.CreateDirectory(_root);

    private string Write(string relative, byte fill, int size = 1000)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[size];
        Array.Fill(data, fill);
        File.WriteAllBytes(path, data);
        return path;
    }

    private DuplicateScanResult Scan(CrcIndex index) => DuplicateScanner.Scan(index, includeVideos: false);

    [Fact]
    public void Index_is_stored_in_the_photo_database_and_only_changes_are_written()
    {
        var modified = new DateTime(2024, 5, 1, 10, 0, 0, 123, DateTimeKind.Utc).AddTicks(4567);
        var index = CrcIndex.LoadUnshared(_root);
        index.Set(@"Photos\2024\a.jpg", 10, modified, "AAAAAAAA");
        index.Set(@"Photos\2024\b.jpg", 20, modified, "BBBBBBBB");
        index.SetRewritten(@"Photos\2024\b.jpg", "CCCCCCCC", 30, 21, modified, "DDDDDDDD");
        index.RecordDuplicate("AAAAAAAA", 10, [@"Photos\2024\a.jpg", @"Photos\2023\x.jpg"]);
        index.Save();

        Assert.True(File.Exists(Path.Combine(_root, "_photo-index.db")));
        Assert.False(File.Exists(Path.Combine(_root, "_crc-index.json")));

        var loaded = CrcIndex.LoadUnshared(_root);
        Assert.Equal(2, loaded.Count);
        Assert.True(loaded.TryGet(@"photos\2024\A.jpg", 10, modified, out var crc)); // paths ignore case
        Assert.Equal("AAAAAAAA", crc);
        Assert.Equal(30, loaded.OriginalSizeOf(@"Photos\2024\b.jpg"));
        var group = Assert.Single(loaded.Groups);
        Assert.Equal([@"Photos\2023\x.jpg", @"Photos\2024\a.jpg"], group.Files);

        // a removed file and a grown group are written too; the group stays
        loaded.RemoveAllExcept(new HashSet<string>([@"Photos\2024\b.jpg"], StringComparer.OrdinalIgnoreCase));
        loaded.RecordDuplicate("AAAAAAAA", 10, [@"Photos\2025\y.jpg"]);
        loaded.Save();

        var again = CrcIndex.LoadUnshared(_root);
        Assert.Equal(1, again.Count);
        Assert.False(again.TryGet(@"Photos\2024\a.jpg", 10, modified, out _));
        Assert.Equal(3, Assert.Single(again.Groups).Files.Count);
    }

    [Fact]
    public void Only_the_year_folders_are_searched_and_old_entries_elsewhere_are_dropped()
    {
        Write(@"Photos\2024\a.jpg", 7);
        Write(@"Photos\2025\b.jpg", 7);
        Write(@"Photos\2025\c.jpg", 9);
        Write(@"Photos\Sonstiges\a-copy.jpg", 7);          // not a year folder
        Write(@"Alben\Urlaub\a.jpg", 7);                    // album copy
        Write(@"posterXXL DE Fotobücher\Buch\_1.jpg", 9);   // photo book export

        // an older version had recorded copies outside the year folders
        var old = CrcIndex.LoadUnshared(_root);
        old.RecordDuplicate("OLD00001", 5, [@"Photos\2024\x.jpg", @"posterXXL DE Fotobücher\Buch\_2.jpg"]);
        old.RecordDuplicate("OLD00002", 6, [@"Photos\2024\y.jpg", @"Photos\2023\y.jpg", @"Alben\Urlaub\y.jpg"]);
        old.Set(@"Alben\Urlaub\y.jpg", 6, DateTime.UtcNow, "OLD00002");
        old.Save();

        var index = CrcIndex.LoadUnshared(_root);
        Assert.DoesNotContain(index.Groups, g => g.Crc == "OLD00001");        // only one name was left
        Assert.Equal([@"Photos\2023\y.jpg", @"Photos\2024\y.jpg"], index.Groups.Single(g => g.Crc == "OLD00002").Files);

        var result = Scan(index);
        Assert.All(result.Groups.SelectMany(g => g.Files), f => Assert.StartsWith(@"Photos\20", f));
        Assert.Equal([@"Photos\2024\a.jpg", @"Photos\2025\b.jpg"], result.Groups.Single(g => g.Crc != "OLD00002").Files);

        var reloaded = CrcIndex.LoadUnshared(_root);
        Assert.DoesNotContain(reloaded.Groups.SelectMany(g => g.Files), f => !f.StartsWith(@"Photos\20"));
    }

    [Fact]
    public void Finds_files_with_the_same_content_and_stores_both_names()
    {
        Write(@"Photos\2024\IMG-20240101-WA0001.jpg", 7);
        Write(@"Photos\2025\20250101_100000.jpg", 7);
        Write(@"Photos\2025\20250102_100000.jpg", 8);

        var result = Scan(CrcIndex.LoadUnshared(_root));

        var group = Assert.Single(result.Groups);
        Assert.Equal([@"Photos\2024\IMG-20240101-WA0001.jpg", @"Photos\2025\20250101_100000.jpg"], group.Files);

        // Stored in the JSON file in the archive root.
        var reloaded = CrcIndex.LoadUnshared(_root);
        Assert.Equal(3, reloaded.Count);
        Assert.Single(reloaded.Groups);
    }

    [Fact]
    public void Unchanged_files_are_not_hashed_again()
    {
        Write(@"Photos\2025\a.jpg", 1);
        Write(@"Photos\2025\b.jpg", 2);
        Assert.Equal(2, Scan(CrcIndex.LoadUnshared(_root)).Hashed);

        Write(@"Photos\2025\c.jpg", 3);
        var second = Scan(CrcIndex.LoadUnshared(_root));
        Assert.Equal(1, second.Hashed);
        Assert.Equal(2, second.FromCache);
    }

    [Fact]
    public void A_changed_file_is_hashed_again()
    {
        var path = Write(@"Photos\2025\a.jpg", 1);
        Scan(CrcIndex.LoadUnshared(_root));
        File.WriteAllBytes(path, new byte[1000]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));

        Assert.Equal(1, Scan(CrcIndex.LoadUnshared(_root)).Hashed);
    }

    [Fact]
    public void Recheck_all_finds_a_change_that_kept_size_and_date()
    {
        var path = Write(@"Photos\2025\a.jpg", 1);
        Write(@"Photos\2025\b.jpg", 2);
        var stamp = File.GetLastWriteTimeUtc(path);
        Scan(CrcIndex.LoadUnshared(_root));
        // same size and date, other content: now a copy of b
        var data = new byte[1000];
        Array.Fill(data, (byte)2);
        File.WriteAllBytes(path, data);
        File.SetLastWriteTimeUtc(path, stamp);

        Assert.Empty(Scan(CrcIndex.LoadUnshared(_root)).Groups);
        var forced = DuplicateScanner.Scan(CrcIndex.LoadUnshared(_root), includeVideos: false, recheckAll: true);

        Assert.Equal((2, 0), (forced.Hashed, forced.FromCache));
        Assert.Single(forced.Groups);
    }

    [Fact]
    public void Groups_are_kept_after_deleting_a_duplicate()
    {
        Write(@"Photos\2025\a.jpg", 1);
        var b = Write(@"Photos\2025\b.jpg", 1);
        Scan(CrcIndex.LoadUnshared(_root));
        File.Delete(b);

        var result = Scan(CrcIndex.LoadUnshared(_root));

        Assert.Equal([@"Photos\2025\a.jpg", @"Photos\2025\b.jpg"], Assert.Single(result.Groups).Files);
    }

    [Fact]
    public void Sync_skips_a_deleted_duplicate_instead_of_copying_it_again()
    {
        Write(@"Photos\2024\IMG-20240101-WA0001.jpg", 7);
        var dup = Write(@"Photos\2024\20240101_100000.jpg", 7);
        var index = CrcIndex.LoadUnshared(_root);
        Scan(index);
        File.Delete(dup); // user cleans up the duplicate

        var phone = new FakePhone();
        phone.Add(@"DCIM\Camera\20240101_100000.jpg", 1000, fill: 7);
        var result = new PhoneImporter { ReserveBytes = 0 }.Run(phone,
            new ImportOptions { DestinationRoot = _root, CrcIndex = index }, new ImportLedger());

        Assert.Equal(0, result.FilesCopied);
        Assert.Equal(1, result.FilesAlreadyPresent);
        Assert.False(File.Exists(dup));
    }

    [Fact]
    public void Sync_does_not_copy_a_picture_that_is_already_in_the_archive_under_another_name()
    {
        Write(@"Photos\2023\holiday.jpg", 9, size: 300_000);
        var index = CrcIndex.LoadUnshared(_root);
        Scan(index);

        var phone = new FakePhone();
        phone.Add(@"DCIM\Camera\20230705_120000.jpg", 300_000, fill: 9);
        phone.Add(@"DCIM\Camera\20230706_120000.jpg", 300_000, fill: 4);
        var result = new PhoneImporter { ReserveBytes = 0 }.Run(phone,
            new ImportOptions { DestinationRoot = _root, CrcIndex = index }, new ImportLedger());

        Assert.Equal(1, result.FilesCopied);
        Assert.Equal(1, result.FilesAlreadyPresent);
        Assert.False(File.Exists(Path.Combine(_root, "Photos", "2023", "20230705_120000.jpg")));
        Assert.Equal([@"Photos\2023\20230705_120000.jpg", @"Photos\2023\holiday.jpg"], Assert.Single(index.Groups).Files);

        // The copied picture went into the index, so the next scan does not read it again.
        var rescan = Scan(CrcIndex.LoadUnshared(_root));
        Assert.Equal(0, rescan.Hashed);
    }

    [Fact]
    public void A_cancelled_scan_keeps_the_crcs_computed_so_far()
    {
        for (int i = 0; i < 5; i++) Write($@"Photos\2025\{i}.jpg", (byte)i);
        using var cts = new CancellationTokenSource();
        int seen = 0;
        var result = DuplicateScanner.Scan(CrcIndex.LoadUnshared(_root), false,
            progress: p => { if (p.Hashed >= 2 && seen++ == 0) cts.Cancel(); }, ct: cts.Token);

        Assert.False(result.Completed);
        Assert.InRange(CrcIndex.LoadUnshared(_root).Count, 2, 4);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
