using Octopus.App.AgentGui;
using Octopus.App.Tests.Files;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Parked copies of sent pictures live in a private folder and stay bounded in count, size and age.</summary>
public sealed class AttachmentPreviewFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Directory.CreateTempSubdirectory("octopus-previews-").FullName, "attachment-previews");

    public void Dispose() => Directory.Delete(Directory.GetParent(_root)!.FullName, recursive: true);

    private static byte[] Picture(int seed) => TestImages.Png(20 + seed, 20 + seed);

    [Fact]
    public void Previews_are_never_stored_in_the_shared_temp_directory()
    {
        var shared = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        var dir = Path.GetFullPath(AttachmentPreviewFiles.DirectoryPath!);
        Assert.DoesNotContain("octopus-attachment-previews", dir);
        Assert.NotEqual(shared, Path.GetDirectoryName(dir)); // a direct child of the temp directory would be world-listable on Unix
    }

    [Fact]
    public void Parked_picture_round_trips_and_the_same_picture_is_stored_once()
    {
        var bytes = Picture(1);
        var first = AttachmentPreviewFiles.Park(bytes, "image/png", _root);
        var second = AttachmentPreviewFiles.Park(bytes, "image/png", _root);

        Assert.NotNull(first);
        Assert.Equal(first, second);
        Assert.Single(Directory.GetFiles(_root));
        Assert.Equal(bytes, AttachmentPreviewFiles.Read(first!));
        Assert.EndsWith(".png", first);
        Assert.EndsWith(".jpg", AttachmentPreviewFiles.Park(Picture(2), "image/jpeg", _root));
    }

    [Fact]
    public void Folder_and_files_are_private_to_the_current_user_on_unix()
    {
        if (OperatingSystem.IsWindows()) return; // inherits the per-user profile's ACL; see the Windows validation note
        // A folder left world-readable by an earlier run is tightened, not trusted.
        Directory.CreateDirectory(_root);
        File.SetUnixFileMode(_root, (UnixFileMode)0b_111_101_101);

        var path = AttachmentPreviewFiles.Park(Picture(3), "image/png", _root)!;

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_root));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void Count_is_bounded_and_the_oldest_pictures_go_first()
    {
        Directory.CreateDirectory(_root);
        var now = DateTime.UtcNow;
        var names = new List<string>();
        for (var i = 0; i < 10; i++)
        {
            var path = Path.Combine(_root, $"p{i}.png");
            File.WriteAllBytes(path, [1, 2, 3]);
            File.SetLastWriteTimeUtc(path, now.AddMinutes(-i)); // p0 is the newest
            names.Add(path);
        }

        AttachmentPreviewFiles.Prune(_root, now, maxFiles: 4, maxBytes: long.MaxValue);

        Assert.Equal(["p0.png", "p1.png", "p2.png", "p3.png"], Directory.GetFiles(_root).Select(f => Path.GetFileName(f)!).Order().ToArray());
    }

    [Fact]
    public void Total_size_is_bounded()
    {
        Directory.CreateDirectory(_root);
        var now = DateTime.UtcNow;
        for (var i = 0; i < 5; i++)
        {
            var path = Path.Combine(_root, $"p{i}.png");
            File.WriteAllBytes(path, new byte[100]);
            File.SetLastWriteTimeUtc(path, now.AddMinutes(-i));
        }

        AttachmentPreviewFiles.Prune(_root, now, maxFiles: 100, maxBytes: 250);

        Assert.Equal(["p0.png", "p1.png"], Directory.GetFiles(_root).Select(f => Path.GetFileName(f)!).Order().ToArray());
    }

    [Fact]
    public void Expired_pictures_and_stale_temp_files_are_removed_but_recent_ones_stay()
    {
        Directory.CreateDirectory(_root);
        var now = DateTime.UtcNow;
        void Make(string name, TimeSpan age)
        {
            var path = Path.Combine(_root, name);
            File.WriteAllBytes(path, [1]);
            File.SetLastWriteTimeUtc(path, now - age);
        }
        Make("old.png", AttachmentPreviewFiles.MaxAge + TimeSpan.FromMinutes(1));
        Make("recent.png", TimeSpan.FromHours(3));
        Make(".stale.tmp", TimeSpan.FromHours(2));
        Make(".writing.tmp", TimeSpan.FromMinutes(1));

        AttachmentPreviewFiles.Prune(_root, now);

        Assert.Equal(new[] { ".writing.tmp", "recent.png" }, Directory.GetFiles(_root).Select(f => Path.GetFileName(f)!).Order().ToArray());
    }

    [Fact]
    public void Parking_evicts_in_the_same_call_so_the_folder_never_exceeds_its_budget()
    {
        for (var i = 0; i < AttachmentPreviewFiles.MaxFiles + 6; i++)
        {
            Assert.NotNull(AttachmentPreviewFiles.Park(Picture(i), "image/png", _root));
        }
        Assert.Equal(AttachmentPreviewFiles.MaxFiles, Directory.GetFiles(_root).Length);
    }

    [Fact]
    public void Oversized_empty_or_unlocated_pictures_are_not_parked()
    {
        Assert.Null(AttachmentPreviewFiles.Park([], "image/png", _root));
        Assert.Null(AttachmentPreviewFiles.Park(new byte[AttachmentPreviewFiles.MaxFileBytes + 1], "image/png", _root));
        Assert.Null(AttachmentPreviewFiles.Park(Picture(1), "image/png", null));
        Assert.False(Directory.Exists(_root));
    }
}
