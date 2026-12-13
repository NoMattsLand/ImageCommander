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
    public void Finds_files_with_the_same_content_and_stores_both_names()
    {
        Write(@"2024\IMG-20240101-WA0001.jpg", 7);
        Write(@"2025\20250101_100000.jpg", 7);
        Write(@"2025\20250102_100000.jpg", 8);

        var result = Scan(CrcIndex.LoadUnshared(_root));

        var group = Assert.Single(result.Groups);
        Assert.Equal([@"2024\IMG-20240101-WA0001.jpg", @"2025\20250101_100000.jpg"], group.Files);

        // Stored in the JSON file in the archive root.
        var reloaded = CrcIndex.LoadUnshared(_root);
        Assert.Equal(3, reloaded.Count);
        Assert.Single(reloaded.Groups);
    }

    [Fact]
    public void Unchanged_files_are_not_hashed_again()
    {
        Write(@"2025\a.jpg", 1);
        Write(@"2025\b.jpg", 2);
        Assert.Equal(2, Scan(CrcIndex.LoadUnshared(_root)).Hashed);

        Write(@"2025\c.jpg", 3);
        var second = Scan(CrcIndex.LoadUnshared(_root));
        Assert.Equal(1, second.Hashed);
        Assert.Equal(2, second.FromCache);
    }

    [Fact]
    public void A_changed_file_is_hashed_again()
    {
        var path = Write(@"2025\a.jpg", 1);
        Scan(CrcIndex.LoadUnshared(_root));
        File.WriteAllBytes(path, new byte[1000]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));

        Assert.Equal(1, Scan(CrcIndex.LoadUnshared(_root)).Hashed);
    }

    [Fact]
    public void Groups_are_kept_after_deleting_a_duplicate()
    {
        Write(@"2025\a.jpg", 1);
        var b = Write(@"2025\b.jpg", 1);
        Scan(CrcIndex.LoadUnshared(_root));
        File.Delete(b);

        var result = Scan(CrcIndex.LoadUnshared(_root));

        Assert.Equal([@"2025\a.jpg", @"2025\b.jpg"], Assert.Single(result.Groups).Files);
    }

    [Fact]
    public void Sync_skips_a_deleted_duplicate_instead_of_copying_it_again()
    {
        Write(@"2024\IMG-20240101-WA0001.jpg", 7);
        var dup = Write(@"2024\20240101_100000.jpg", 7);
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
        Write(@"2023\holiday.jpg", 9, size: 300_000);
        var index = CrcIndex.LoadUnshared(_root);
        Scan(index);

        var phone = new FakePhone();
        phone.Add(@"DCIM\Camera\20230705_120000.jpg", 300_000, fill: 9);
        phone.Add(@"DCIM\Camera\20230706_120000.jpg", 300_000, fill: 4);
        var result = new PhoneImporter { ReserveBytes = 0 }.Run(phone,
            new ImportOptions { DestinationRoot = _root, CrcIndex = index }, new ImportLedger());

        Assert.Equal(1, result.FilesCopied);
        Assert.Equal(1, result.FilesAlreadyPresent);
        Assert.False(File.Exists(Path.Combine(_root, "2023", "20230705_120000.jpg")));
        Assert.Equal([@"2023\20230705_120000.jpg", @"2023\holiday.jpg"], Assert.Single(index.Groups).Files);

        // The copied picture went into the index, so the next scan does not read it again.
        var rescan = Scan(CrcIndex.LoadUnshared(_root));
        Assert.Equal(0, rescan.Hashed);
    }

    [Fact]
    public void A_cancelled_scan_keeps_the_crcs_computed_so_far()
    {
        for (int i = 0; i < 5; i++) Write($@"2025\{i}.jpg", (byte)i);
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
