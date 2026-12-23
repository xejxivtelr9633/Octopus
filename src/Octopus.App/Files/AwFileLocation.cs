
namespace Octopus.App.Files;

/// <summary>
/// File location metadata rendered in <see cref="AwFileHeaderBar"/>: folder breadcrumb (relative to the project
/// when inside it), file label, and optional remote/SSH path information (#390).
/// </summary>
public sealed record AwFileLocation(
    string FilePath,
    string Folder,
    string Label,
    bool IsRemote = false,
    string? RemotePath = null,
    string? ProjectRoot = null)
{
    public string FileName => string.IsNullOrWhiteSpace(FilePath) ? Label : Path.GetFileName(FilePath);

    public string DisplayPath => IsRemote && !string.IsNullOrWhiteSpace(RemotePath) ? RemotePath : FilePath;

    public string RelativePath
    {
        get
        {
            if (IsRemote && !string.IsNullOrWhiteSpace(RemotePath))
            {
                return TryComputeRemoteRelativePath(RemotePath, ProjectRoot) ?? RemotePath.Replace('\\', '/');
            }

            if (!string.IsNullOrWhiteSpace(ProjectRoot) && !string.IsNullOrWhiteSpace(FilePath))
            {
                var rel = Path.GetRelativePath(ProjectRoot, FilePath).Replace('\\', '/');
                if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
                {
                    return rel;
                }
            }

            return FilePath.Replace('\\', '/');
        }
    }

    public static AwFileLocation Of(string path, string? projectRoot = null)
    {
        var shown = path;
        if (!string.IsNullOrWhiteSpace(projectRoot) && !string.IsNullOrWhiteSpace(path))
        {
            var relative = Path.GetRelativePath(projectRoot, path);
            if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
            {
                shown = relative;
            }
        }

        shown = shown.Replace('\\', '/');
        var cut = shown.LastIndexOf('/');
        return cut < 0
            ? new AwFileLocation(path, string.Empty, shown, IsRemote: false, RemotePath: null, ProjectRoot: projectRoot)
            : new AwFileLocation(path, shown[..(cut + 1)], shown[(cut + 1)..], IsRemote: false, RemotePath: null, ProjectRoot: projectRoot);
    }

    public static AwFileLocation Remote(string localCopyPath, string remotePath, string? projectRoot = null)
    {
        var normalized = remotePath.Replace('\\', '/');
        var shown = TryComputeRemoteRelativePath(normalized, projectRoot) ?? normalized;
        var cut = shown.LastIndexOf('/');
        var folder = cut >= 0 ? shown[..(cut + 1)] : string.Empty;
        var label = cut >= 0 ? shown[(cut + 1)..] : shown;
        return new AwFileLocation(localCopyPath, folder, label, IsRemote: true, RemotePath: remotePath, ProjectRoot: projectRoot);
    }

    private static string? TryComputeRemoteRelativePath(string remotePath, string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(remotePath) || string.IsNullOrWhiteSpace(projectRoot))
        {
            return null;
        }

        var normalizedPath = remotePath.Replace('\\', '/');
        var normalizedRoot = projectRoot.Replace('\\', '/');
        if (normalizedRoot.Length > 1)
        {
            normalizedRoot = normalizedRoot.TrimEnd('/');
        }

        if (normalizedRoot == "/")
        {
            return normalizedPath.Length > 1 && normalizedPath[0] == '/'
                ? normalizedPath[1..]
                : null;
        }

        if (normalizedPath.Length > normalizedRoot.Length + 1
            && normalizedPath.StartsWith(normalizedRoot, StringComparison.Ordinal)
            && normalizedPath[normalizedRoot.Length] == '/')
        {
            return normalizedPath[(normalizedRoot.Length + 1)..];
        }

        return null;
    }
}
