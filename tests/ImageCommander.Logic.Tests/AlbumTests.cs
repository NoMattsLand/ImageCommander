using ImageCommander.Logic.Albums;
using ImageCommander.Logic.Infrastructure;
using ImageCommander.Logic.Recognition;

namespace ImageCommander.Logic.Tests;

public sealed class AlbumTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ic-tests", Guid.NewGuid().ToString("N"));

    public AlbumTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    private string Write(string relative, string content, DateTime? time = null)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTime(path, time ?? new DateTime(2024, 5, 1, 12, 0, 0));
        return path;
    }

    private PhotoIndex IndexWith(params string[] paths)
    {
        var index = PhotoIndex.ForArchive(_root);
        index.Upsert(paths.Select((p, i) => new PhotoRecord(p, 10, DateTime.UtcNow, new DateTime(2024, 1, 1).AddDays(i),
            DateSource.Exif, null, null, null)).ToList());
        return index;
    }

    [Fact]
    public void Album_keeps_each_picture_once_and_gives_same_names_a_number()
    {
        var index = IndexWith(@"2023\IMG-1.jpg", @"2024\IMG-1.jpg", @"2024\b.jpg");
        var id = index.CreateAlbum("Urlaub");

        Assert.Equal(2, index.AddToAlbum(id, [@"2023\IMG-1.jpg", @"2024\IMG-1.jpg"]));
        Assert.Equal(1, index.AddToAlbum(id, [@"2023\IMG-1.jpg", @"2024\b.jpg"]));

        var entries = index.AlbumEntries(id).ToDictionary(e => e.RelativePath, e => e.FileName);
        Assert.Equal("IMG-1.jpg", entries[@"2023\IMG-1.jpg"]);
        Assert.Equal("IMG-1 (1).jpg", entries[@"2024\IMG-1.jpg"]);
        Assert.Equal(3, index.Albums().Single().Pictures);

        var (hits, total) = index.Search(new PhotoQuery(AlbumId: id));
        Assert.Equal(3, total);
        Assert.Equal(1, index.RemoveFromAlbum(id, [@"2024\b.jpg"]));
        Assert.Equal(2, index.Search(new PhotoQuery(AlbumId: id)).Total);
        Assert.Equal(3, index.Search(new PhotoQuery()).Total);
    }

    [Fact]
    public void Album_names_are_unique_ignoring_case()
    {
        var index = IndexWith();
        var a = index.CreateAlbum("Urlaub");
        Assert.Equal(a, index.CreateAlbum("urlaub"));
        var b = index.CreateAlbum("Geburtstag");
        Assert.False(index.RenameAlbum(b, "URLAUB"));
        Assert.True(index.RenameAlbum(b, "Feier"));
        index.DeleteAlbum(a);
        Assert.Equal(["Feier"], index.Albums().Select(x => x.Name));
    }

    [Fact]
    public void Folder_sync_copies_updates_and_removes_extra_files_only_when_asked()
    {
        Write(@"2024\a.jpg", "aaa");
        Write(@"2024\b.jpg", "bbb");
        var entries = new List<AlbumEntry> { new(@"2024\a.jpg", "a.jpg"), new(@"2024\b.jpg", "b.jpg"), new(@"2024\gone.jpg", "gone.jpg") };

        var plan = AlbumFolderSync.Plan(_root, "Urlaub: Sommer", entries);
        Assert.Equal(Path.Combine(_root, "Alben", "Urlaub_ Sommer"), plan.Folder);
        Assert.Equal(2, plan.ToCopy.Count);
        Assert.Equal([@"2024\gone.jpg"], plan.Missing);
        Assert.Equal(2, AlbumFolderSync.Apply(plan, removeExtra: true, toRecycleBin: false).Copied);
        Assert.Equal("aaa", File.ReadAllText(Path.Combine(plan.Folder, "a.jpg")));

        // nothing to do, then a changed original and a file that does not belong
        Assert.Empty(AlbumFolderSync.Plan(_root, "Urlaub: Sommer", entries).ToCopy);
        Write(@"2024\a.jpg", "aaaa");
        File.WriteAllText(Path.Combine(plan.Folder, "fremd.jpg"), "x");
        entries.RemoveAt(1); // b left the album

        plan = AlbumFolderSync.Plan(_root, "Urlaub: Sommer", entries);
        Assert.Single(plan.ToCopy);
        Assert.Equal(["b.jpg", "fremd.jpg"], plan.Extra.Select(Path.GetFileName));

        var kept = AlbumFolderSync.Apply(plan, removeExtra: false, toRecycleBin: false);
        Assert.Equal((1, 0), (kept.Copied, kept.Removed));
        Assert.True(File.Exists(Path.Combine(plan.Folder, "b.jpg")));
        Assert.Equal("aaaa", File.ReadAllText(Path.Combine(plan.Folder, "a.jpg")));

        var removed = AlbumFolderSync.Apply(AlbumFolderSync.Plan(_root, "Urlaub: Sommer", entries), removeExtra: true, toRecycleBin: false);
        Assert.Equal(2, removed.Removed);
        Assert.Equal(["a.jpg"], Directory.GetFiles(plan.Folder).Select(Path.GetFileName));
    }

    [Fact]
    public void Archive_scans_look_only_in_Photos()
    {
        Write(@"Photos\2024\a.jpg", "aaa");
        Write(@"Alben\Urlaub\a.jpg", "aaa");
        Write(@"top.jpg", "t");
        Write(@"2023\old.jpg", "o");
        Write(@"posterXXL\p.jpg", "p");

        var files = ArchiveLayout.EnumerateFiles(_root).Select(f => Path.GetRelativePath(_root, f.FullName)).Order().ToList();

        Assert.Equal([@"Photos\2024\a.jpg"], files);
    }
}
