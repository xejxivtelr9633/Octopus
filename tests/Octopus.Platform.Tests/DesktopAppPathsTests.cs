using System.Runtime.InteropServices;
using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Windows;

namespace Octopus.Platform.Tests;

[Collection("UnixPermissions")]
public sealed class DesktopAppPathsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "octopus-desktop-paths-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public void Mac_Windows_and_Linux_default_data_directory_to_dot_octopus_under_home()
    {
        var macHome = Path.Combine(_root, "mac");
        var winHome = Path.Combine(_root, "win");
        var linuxHome = Path.Combine(_root, "linux");

        var mac = new MacAppPaths(macHome);
        var win = new WindowsAppPaths(winHome, Path.Combine(winHome, "AppData", "Roaming"), Path.Combine(winHome, "AppData", "Local"));
        var linux = new LinuxAppPaths(linuxHome, Path.Combine(linuxHome, ".config"), Path.Combine(linuxHome, ".cache"));

        Assert.Equal(Path.Combine(macHome, ".octopus"), mac.DataDirectory);
        Assert.Equal(Path.Combine(macHome, "Library", "Caches", "Octopus"), mac.CacheDirectory);

        Assert.Equal(Path.Combine(winHome, ".octopus"), win.DataDirectory);
        Assert.Equal(Path.Combine(winHome, "AppData", "Local", "Octopus", "Cache"), win.CacheDirectory);

        Assert.Equal(Path.Combine(linuxHome, ".octopus"), linux.DataDirectory);
        Assert.Equal(Path.Combine(linuxHome, ".cache", "octopus"), linux.CacheDirectory);
    }

    [Fact]
    public void Mac_migrates_legacy_application_support_data_even_when_ssh_and_workspaces_already_exist()
    {
        var home = Path.Combine(_root, "migrate-mac");
        var legacy = Path.Combine(home, "Library", "Application Support", "Octopus");
        var target = Path.Combine(home, ".octopus");

        Directory.CreateDirectory(Path.Combine(legacy, "remote"));
        File.WriteAllText(Path.Combine(legacy, "settings.json"), "{\"theme\":\"dark\"}");
        File.WriteAllText(Path.Combine(legacy, "projects.json"), "{\"projects\":[]}");
        File.WriteAllText(Path.Combine(legacy, "remote", "hosts.json"), "{\"hosts\":[]}");

        // Existing ~/.octopus/ssh, workspaces, and logs should remain untouched and must not block migration.
        Directory.CreateDirectory(Path.Combine(target, "ssh"));
        Directory.CreateDirectory(Path.Combine(target, "workspaces"));
        Directory.CreateDirectory(Path.Combine(target, "logs"));
        File.WriteAllText(Path.Combine(target, "logs", "crash-1.log"), "keep-me");

        var paths = new MacAppPaths(home);
        Assert.Equal(target, paths.DataDirectory);

        Assert.Equal("{\"theme\":\"dark\"}", File.ReadAllText(Path.Combine(target, "settings.json")));
        Assert.Equal("{\"projects\":[]}", File.ReadAllText(Path.Combine(target, "projects.json")));
        Assert.Equal("{\"hosts\":[]}", File.ReadAllText(Path.Combine(target, "remote", "hosts.json")));
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(target, "logs", "crash-1.log")));
        // Legacy copy stays intact so rollback or running processes are never broken.
        Assert.True(File.Exists(Path.Combine(legacy, "settings.json")));
    }

    [Fact]
    public void Migration_does_not_overwrite_existing_core_data_in_dot_octopus()
    {
        var home = Path.Combine(_root, "no-overwrite");
        var legacy = Path.Combine(home, ".config", "octopus");
        var target = Path.Combine(home, ".octopus");

        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "settings.json"), "legacy");
        File.WriteAllText(Path.Combine(legacy, "projects.json"), "legacy-projects");

        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "settings.json"), "current");

        var paths = new LinuxAppPaths(home, Path.Combine(home, ".config"), Path.Combine(home, ".cache"));
        Assert.Equal(target, paths.DataDirectory);

        Assert.Equal("current", File.ReadAllText(Path.Combine(target, "settings.json")));
        Assert.False(File.Exists(Path.Combine(target, "projects.json")));
    }

    [Fact]
    public void Unix_data_directories_are_created_and_tightened_to_0700_under_umask_022()
    {
        if (OperatingSystem.IsWindows()) return;

        var previousUmask = umask(0x12); // 022 octal
        try
        {
            const UnixFileMode expectedDirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

            // Control check: default Directory.CreateDirectory under umask 022 produces group/other read+exec.
            var controlDir = Directory.CreateDirectory(Path.Combine(_root, "control-dir")).FullName;
            Assert.NotEqual(UnixFileMode.None, File.GetUnixFileMode(controlDir) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead));

            var macHome = Path.Combine(_root, "perm-mac");
            var linuxHome = Path.Combine(_root, "perm-linux");
            var fixedDir = Path.Combine(_root, "perm-fixed");

            // Pre-create permissive 0755 directories to verify tightening of existing directories too.
            var preMacData = Path.Combine(macHome, ".octopus");
            var preLinuxData = Path.Combine(linuxHome, ".octopus");
            Directory.CreateDirectory(preMacData);
            Directory.CreateDirectory(preLinuxData);
            File.SetUnixFileMode(preMacData, expectedDirMode | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            File.SetUnixFileMode(preLinuxData, expectedDirMode | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

            var mac = new MacAppPaths(macHome);
            var linux = new LinuxAppPaths(linuxHome, Path.Combine(linuxHome, ".config"), Path.Combine(linuxHome, ".cache"));
            var fixedPaths = new FixedAppPaths(fixedDir);

            Assert.Equal(expectedDirMode, File.GetUnixFileMode(mac.DataDirectory));
            Assert.Equal(expectedDirMode, File.GetUnixFileMode(linux.DataDirectory));
            Assert.Equal(expectedDirMode, File.GetUnixFileMode(fixedPaths.DataDirectory));
        }
        finally
        {
            umask(previousUmask);
        }
    }

    [Fact]
    public void Legacy_migration_sets_0700_directory_and_strips_group_other_permissions_from_migrated_files()
    {
        if (OperatingSystem.IsWindows()) return;

        var previousUmask = umask(0x12); // 022 octal
        try
        {
            var home = Path.Combine(_root, "perm-migrate");
            var legacy = Path.Combine(home, ".config", "octopus");
            Directory.CreateDirectory(legacy);
            var legacySettings = Path.Combine(legacy, "settings.json");
            File.WriteAllText(legacySettings, "{\"version\":1}");
            File.SetUnixFileMode(legacySettings, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

            var paths = new LinuxAppPaths(home, Path.Combine(home, ".config"), Path.Combine(home, ".cache"));
            var dataDir = paths.DataDirectory;

            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dataDir));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(dataDir, "settings.json")));
        }
        finally
        {
            umask(previousUmask);
        }
    }

    [DllImport("libc", EntryPoint = "umask")]
    private static extern uint umask(uint mask);
}
