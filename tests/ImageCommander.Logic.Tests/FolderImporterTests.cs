using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Import;

namespace ImageCommander.Logic.Tests;

public sealed class FolderImporterTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "ic-tests", Guid.NewGuid().ToString("N"));
    private readonly FolderImporter _importer = new() { ReserveBytes = 0 };
    private string Source => Path.Combine(_base, "Urlaub");
    private string Dest => Path.Combine(_base, "Archiv");

    public void Dispose()
    {
        try { Directory.Delete(_base, recursive: true); } catch { /* temp */ }
    }

    private string Write(string folder, string relative, string content, DateTime? time = null)
    {
        var path = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTime(path, time ?? new DateTime(2019, 7, 1, 10, 0, 0));
        return path;
    }

    private FolderImportResult Run(CrcIndex? index = null, bool videos = false, string? source = null) =>
        _importer.Run(new FolderImportOptions { SourceFolder = source ?? Source, DestinationRoot = Dest, IncludeVideos = videos, CrcIndex = index });

    private string[] ArchiveFiles() =>
        Directory.GetFiles(Dest, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(Dest, p))
            .Where(p => !p.StartsWith('_')).Order().ToArray();

    [Fact]
    public void Copies_pictures_of_the_folder_and_its_subfolders_into_year_folders()
    {
        Write(Source, "IMG_20210304_101010.jpg", "a");
        Write(Source, @"Tag 2\strand.jpg", "b", new DateTime(2020, 8, 2));
        Write(Source, "notiz.txt", "x");
        Write(Source, "film.mp4", "v");

        var result = Run();

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(2, result.FilesCopied);
        Assert.Equal([@"Photos\2020\strand.jpg", @"Photos\2021\IMG_20210304_101010.jpg"], ArchiveFiles());
        Assert.Equal([@"Photos\2021\IMG_20210304_101010.jpg", @"Photos\2020\strand.jpg"], result.ArchivePaths);
        Assert.True(File.Exists(Path.Combine(Source, "notiz.txt"))); // the source is left alone
        Assert.Equal(new DateTime(2020, 8, 2), File.GetLastWriteTime(Path.Combine(Dest, "Photos", "2020", "strand.jpg")));
    }

    [Fact]
    public void Second_run_copies_nothing_but_still_reports_the_archive_paths()
    {
        Write(Source, "a.jpg", "a");
        Run();

        var again = Run();

        Assert.Equal(0, again.FilesCopied);
        Assert.Equal(1, again.FilesAlreadyPresent);
        Assert.Equal([@"Photos\2019\a.jpg"], again.ArchivePaths);
        Assert.Equal([@"Photos\2019\a.jpg"], ArchiveFiles());
    }

    [Fact]
    public void Same_content_under_another_name_is_not_copied()
    {
        var index = CrcIndex.LoadUnshared(Dest);
        Write(Dest, @"Photos\2018\original.jpg", "same");
        var existing = new FileInfo(Path.Combine(Dest, "Photos", "2018", "original.jpg"));
        index.Set(@"Photos\2018\original.jpg", existing.Length, existing.LastWriteTimeUtc, CrcIndex.ComputeCrc(existing.FullName));
        Write(Source, "kopie.jpg", "same");
        Write(Source, @"x\kopie2.jpg", "same");

        var result = Run(index);

        Assert.Equal(0, result.FilesCopied);
        Assert.Equal(2, result.FilesAlreadyPresent);
        Assert.Equal([@"Photos\2018\original.jpg"], result.ArchivePaths);
    }

    [Fact]
    public void Different_picture_with_a_taken_name_gets_a_new_name()
    {
        Write(Dest, @"Photos\2019\a.jpg", "old");
        Write(Source, "a.jpg", "newer");

        var result = Run(CrcIndex.LoadUnshared(Dest));

        Assert.Equal(1, result.FilesCopied);
        Assert.Equal([@"Photos\2019\a (1).jpg"], result.ArchivePaths);
    }

    [Fact]
    public void The_archive_and_its_subfolders_are_refused()
    {
        Directory.CreateDirectory(Path.Combine(Dest, "2019"));
        Assert.NotNull(FolderImporter.CheckSource(Dest, Dest));
        Assert.NotNull(FolderImporter.CheckSource(Path.Combine(Dest, "2019"), Dest + "\\"));
        Directory.CreateDirectory(Source);
        Assert.Null(FolderImporter.CheckSource(Source, Dest));
        Directory.CreateDirectory(Dest + "-alt");
        Assert.Null(FolderImporter.CheckSource(Dest + "-alt", Dest)); // only a prefix of the name, not a subfolder

        Assert.Equal(ImportOutcome.DestinationError, Run(source: Path.Combine(Dest, "2019")).Outcome);
    }

    [Fact]
    public void An_archive_inside_the_chosen_folder_is_skipped()
    {
        Write(_base, "oben.jpg", "a");
        Write(Dest, @"Photos\2019\drin.jpg", "b");

        var result = Run(source: _base);

        Assert.Equal(1, result.FilesFound);
        Assert.Equal([@"Photos\2019\drin.jpg", @"Photos\2019\oben.jpg"], ArchiveFiles());
    }
}
