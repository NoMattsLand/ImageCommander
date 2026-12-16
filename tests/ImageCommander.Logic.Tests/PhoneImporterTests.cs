using ImageCommander.Logic.Import;

namespace ImageCommander.Logic.Tests;

public sealed class PhoneImporterTests : IDisposable
{
    private readonly string _dest = Path.Combine(Path.GetTempPath(), "ic-tests", Guid.NewGuid().ToString("N"));
    private readonly FakePhone _phone = new();
    private readonly ImportLedger _ledger = new();
    private readonly PhoneImporter _importer = new() { RetryDelay = TimeSpan.Zero, StallTimeout = TimeSpan.FromSeconds(5), ReserveBytes = 0 };

    private ImportOptions Options(bool videos = false, bool sent = false) =>
        new() { DestinationRoot = _dest, IncludeVideos = videos, IncludeWhatsAppSent = sent };

    private ImportResult Run(ImportOptions? options = null, CancellationToken ct = default) =>
        _importer.Run(_phone, options ?? Options(), _ledger, ct: ct);

    private string[] ArchiveFiles() => Directory.Exists(_dest)
        ? Directory.GetFiles(_dest, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(_dest, p)).Order().ToArray()
        : [];

    [Fact]
    public void Copies_camera_and_whatsapp_pictures_into_year_folders()
    {
        _phone.Add(@"DCIM\Camera\20240816_112330.jpg", 1000);
        _phone.Add(@"DCIM\Camera\20251224_174514.jpg", 2000);
        _phone.Add(@"Android\media\com.whatsapp\WhatsApp\Media\WhatsApp Images\IMG-20230101-WA0001.jpg", 300);
        _phone.Add(@"WhatsApp\Media\WhatsApp Images\IMG-20220505-WA0002.jpeg", 300);
        _phone.Add(@"Android\media\com.whatsapp\WhatsApp\Media\WhatsApp Images\Private\IMG-20210101-WA0003.jpg", 300);

        var result = Run();

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(5, result.FilesCopied);
        Assert.Equal(
            [@"Photos\2021\IMG-20210101-WA0003.jpg", @"Photos\2022\IMG-20220505-WA0002.jpeg", @"Photos\2023\IMG-20230101-WA0001.jpg",
             @"Photos\2024\20240816_112330.jpg", @"Photos\2025\20251224_174514.jpg"],
            ArchiveFiles());
        Assert.Equal(1000, new FileInfo(Path.Combine(_dest, "Photos", "2024", "20240816_112330.jpg")).Length);
        // the copy is written as a hidden partial file; the finished picture must not stay hidden
        Assert.All(ArchiveFiles(), f => Assert.False(File.GetAttributes(Path.Combine(_dest, f)).HasFlag(FileAttributes.Hidden), f));
    }

    [Fact]
    public void Skips_videos_sent_hidden_and_other_folders_by_default()
    {
        _phone.Add(@"DCIM\Camera\20240101_000000.mp4", 10);
        _phone.Add(@"DCIM\Camera\.trashed-123-20240101_000001.jpg", 10);
        _phone.Add(@"DCIM\Camera\.nomedia", 0);
        _phone.Add(@"WhatsApp\Media\WhatsApp Images\Sent\IMG-20240101-WA0001.jpg", 10);
        _phone.Add(@"WhatsApp\Media\WhatsApp Images\.Statuses\abc.jpg", 10);
        _phone.Add(@"WhatsApp\Media\WhatsApp Video\VID-20240101-WA0001.mp4", 10);
        _phone.Add(@"Download\20240101_000002.jpg", 10);

        Assert.Equal(0, Run().FilesCopied);

        var withExtras = Run(Options(videos: true, sent: true));
        Assert.Equal(3, withExtras.FilesCopied); // camera video, Sent picture, WhatsApp video
    }

    [Fact]
    public void Second_run_copies_only_new_files()
    {
        _phone.Add(@"DCIM\Camera\20250101_100000.jpg", 100);
        Assert.Equal(1, Run().FilesCopied);

        _phone.Add(@"DCIM\Camera\20250102_100000.jpg", 100);
        var second = Run();

        Assert.Equal(1, second.FilesFound);
        Assert.Equal(1, second.FilesCopied);
    }

    [Fact]
    public void Deleted_archive_files_are_not_copied_again()
    {
        _phone.Add(@"DCIM\Camera\20250101_100000.jpg", 100);
        Run();
        File.Delete(Path.Combine(_dest, "Photos", "2025", "20250101_100000.jpg"));

        Assert.Equal(0, Run().FilesCopied);
    }

    [Fact]
    public void Files_already_in_the_archive_are_recognised_by_name_and_size()
    {
        Directory.CreateDirectory(Path.Combine(_dest, "Photos", "2024"));
        File.WriteAllBytes(Path.Combine(_dest, "Photos", "2024", "20240816_112330.jpg"), new byte[500]);
        _phone.Add(@"DCIM\Camera\20240816_112330.jpg", 500);

        var result = Run();

        Assert.Equal(0, result.FilesCopied);
        Assert.Equal(1, result.FilesAlreadyPresent);
    }

    [Fact]
    public void Same_name_but_different_picture_gets_a_numbered_name()
    {
        // WhatsApp numbers pictures per day, so both phones have an IMG-20240429-WA0000.jpg.
        Directory.CreateDirectory(Path.Combine(_dest, "Photos", "2024"));
        File.WriteAllBytes(Path.Combine(_dest, "Photos", "2024", "IMG-20240429-WA0000.jpg"), new byte[111]);
        _phone.Add(@"WhatsApp\Media\WhatsApp Images\IMG-20240429-WA0000.jpg", 222);

        Assert.Equal(1, Run().FilesCopied);
        Assert.Equal(222, new FileInfo(Path.Combine(_dest, "Photos", "2024", "IMG-20240429-WA0000 (1).jpg")).Length);

        // Ledger lost (e.g. new PC): still recognised as present, not copied a third time.
        var fresh = new PhoneImporter { RetryDelay = TimeSpan.Zero, ReserveBytes = 0 }.Run(_phone, Options(), new ImportLedger());
        Assert.Equal(1, fresh.FilesAlreadyPresent);
    }

    [Fact]
    public void Unplugging_mid_copy_leaves_no_partial_file_and_resumes_next_time()
    {
        _phone.Add(@"DCIM\Camera\20250101_100000.jpg", 300_000);
        _phone.Add(@"DCIM\Camera\20250102_100000.jpg", 300_000);
        _phone.OnRead = (name, pos) =>
        {
            if (name == "20250102_100000.jpg" && pos > 100_000) _phone.Alive = false;
        };

        var result = Run();

        Assert.Equal(ImportOutcome.DeviceDisconnected, result.Outcome);
        Assert.Equal([@"Photos\2025\20250101_100000.jpg"], ArchiveFiles()); // no .icpartial left behind

        _phone.Alive = true;
        _phone.OnRead = null;
        var resumed = Run();
        Assert.Equal(ImportOutcome.Completed, resumed.Outcome);
        Assert.Equal(1, resumed.FilesFound);
        Assert.Equal(300_000, new FileInfo(Path.Combine(_dest, "Photos", "2025", "20250102_100000.jpg")).Length);
    }

    [Fact]
    public void Transient_read_errors_are_retried()
    {
        _phone.Add(@"DCIM\Camera\20250101_100000.jpg", 200_000);
        int failures = 0;
        _phone.OnRead = (_, pos) => { if (pos > 0 && failures++ < 2) throw new IOException("glitch"); };

        var result = Run();

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal([@"Photos\2025\20250101_100000.jpg"], ArchiveFiles());
    }

    [Fact]
    public void A_file_that_keeps_failing_is_skipped_and_retried_next_session()
    {
        _phone.Add(@"DCIM\Camera\20250101_100000.jpg", 100);
        _phone.Add(@"DCIM\Camera\20250102_100000.jpg", 100);
        _phone.OnRead = (name, _) => { if (name == "20250101_100000.jpg") throw new IOException("bad sector"); };

        var result = Run();

        Assert.Equal(ImportOutcome.CompletedWithErrors, result.Outcome);
        Assert.Equal(1, result.FilesFailed);
        Assert.Equal(1, result.FilesCopied);

        _phone.OnRead = null;
        Assert.Equal(1, Run().FilesCopied);
    }

    [Fact]
    public void A_stalled_transfer_counts_as_disconnect()
    {
        var importer = new PhoneImporter { StallTimeout = TimeSpan.FromMilliseconds(300), RetryDelay = TimeSpan.Zero, ReserveBytes = 0 };
        _phone.Add(@"DCIM\Camera\20250101_100000.jpg", 200_000);
        _phone.OnRead = (_, pos) => { if (pos > 0) { _phone.Alive = false; Thread.Sleep(2000); } };

        var result = importer.Run(_phone, Options(), _ledger);

        Assert.Equal(ImportOutcome.DeviceDisconnected, result.Outcome);
        Thread.Sleep(2000); // let the abandoned read finish
        Assert.Empty(ArchiveFiles());
    }

    [Fact]
    public void Cancelling_removes_the_partial_file()
    {
        using var cts = new CancellationTokenSource();
        _phone.Add(@"DCIM\Camera\20250101_100000.jpg", 300_000);
        _phone.OnRead = (_, pos) => { if (pos > 100_000) cts.Cancel(); };

        var result = Run(ct: cts.Token);

        Assert.Equal(ImportOutcome.Cancelled, result.Outcome);
        Assert.Empty(ArchiveFiles());
        Assert.Equal(0, _ledger.Count);
    }

    [Fact]
    public void Locked_phone_reports_no_storage()
    {
        _phone.Roots.Clear();
        Assert.Equal(ImportOutcome.NoStorage, Run().Outcome);
    }

    [Fact]
    public void Missing_destination_drive_is_a_destination_error()
    {
        _phone.Add(@"DCIM\Camera\20250101_100000.jpg", 10);
        var result = _importer.Run(_phone, new ImportOptions { DestinationRoot = @"Q:\does\not\exist" }, _ledger);
        Assert.Equal(ImportOutcome.DestinationError, result.Outcome);
    }

    [Fact]
    public void Pictures_on_the_sd_card_are_found_too()
    {
        _phone.Roots.Add(@"\SD-Karte");
        _phone.Add(@"DCIM\Camera\20250101_100000.jpg", 10, root: @"\SD-Karte");
        Assert.Equal(1, Run().FilesCopied);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dest, recursive: true); } catch { }
    }
}

public sealed class YearResolverTests
{
    private static readonly DateTime Now = new(2026, 12, 12);

    [Theory]
    [InlineData("20250510_154506(0).jpg", 2025)]
    [InlineData("IMG-20240429-WA0000.jpg", 2024)]
    [InlineData("IMG_20230101_120000.jpg", 2023)]
    [InlineData("PXL_20221231_235959123.jpg", 2022)]
    [InlineData("Screenshot_2021-03-12-10-00-00.png", 2021)]
    public void Uses_the_date_in_the_file_name(string name, int year) =>
        Assert.Equal(year, YearResolver.Resolve(name, new DateTime(2019, 1, 1), Now));

    [Theory]
    [InlineData("DSC0001.jpg")]
    [InlineData("1712345678901.jpg")]
    [InlineData("20251399_000000.jpg")] // month 13
    [InlineData("20300101_000000.jpg")] // future
    public void Falls_back_to_the_phone_date(string name) =>
        Assert.Equal(2019, YearResolver.Resolve(name, new DateTime(2019, 7, 1), Now));
}
