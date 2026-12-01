using Octopus.App.Plugins;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ThemeMascotAssetTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "octopus-mascot-" + Guid.NewGuid().ToString("N"));
    private string Package => Path.Combine(_root, "package");
    private string Theme => Path.Combine(Package, "themes", "theme.json");

    public ThemeMascotAssetTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Theme)!);
        File.WriteAllText(Path.Combine(Package, "pet.json"), "{}");
        File.WriteAllText(Path.Combine(_root, "outside.json"), "{}");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Relative_to_theme_directory_and_parent_inside_package_are_allowed()
    {
        var asset = ThemeMascotAsset.Resolve(Package, Theme, "../pet.json", out var warning);
        Assert.Null(warning);
        Assert.EndsWith("/package/pet.json".Replace('/', Path.DirectorySeparatorChar), asset!.Path, StringComparison.Ordinal);
        Assert.Equal("{}", File.ReadAllText(asset.Path));
    }

    [Theory]
    [InlineData("../../outside.json")]
    [InlineData("../../../package-neighbor/pet.json")]
    [InlineData("missing.json")]
    [InlineData("pet.png")]
    public void Escapes_and_missing_files_are_rejected(string relative)
    {
        Assert.Null(ThemeMascotAsset.Resolve(Package, Theme, relative, out var warning));
        Assert.NotNull(warning);
    }

    [Fact]
    public void Absolute_path_is_rejected_even_inside_package()
    {
        Assert.Null(ThemeMascotAsset.Resolve(Package, Theme, Path.Combine(Package, "pet.json"), out var warning));
        Assert.NotNull(warning);
    }

    [Fact]
    public void File_and_directory_symlinks_cannot_escape_package()
    {
        if (OperatingSystem.IsWindows()) return; // Creating symlinks requires privileges on Windows.
        File.CreateSymbolicLink(Path.Combine(Package, "themes", "link.json"), Path.Combine(_root, "outside.json"));
        Directory.CreateSymbolicLink(Path.Combine(Package, "themes", "linked"), _root);
        Assert.Null(ThemeMascotAsset.Resolve(Package, Theme, "link.json", out _));
        Assert.Null(ThemeMascotAsset.Resolve(Package, Theme, "linked/outside.json", out _));
        File.CreateSymbolicLink(Path.Combine(Package, "themes", "safe.json"), Path.Combine(Package, "pet.json"));
        Assert.NotNull(ThemeMascotAsset.Resolve(Package, Theme, "safe.json", out _));
    }

    [Fact]
    public void One_MiB_is_allowed_but_larger_files_are_rejected()
    {
        var path = Path.Combine(Package, "themes", "big.json");
        using (var stream = File.Create(path)) stream.SetLength(ThemeMascotAsset.MaxBytes);
        Assert.NotNull(ThemeMascotAsset.Resolve(Package, Theme, "big.json", out _));
        using (var stream = File.OpenWrite(path)) stream.SetLength(ThemeMascotAsset.MaxBytes + 1);
        Assert.Null(ThemeMascotAsset.Resolve(Package, Theme, "big.json", out var warning));
        Assert.NotNull(warning);
    }
}
