namespace Octopus.Plugins.Runtime;

public sealed record PluginProjectItemInfo(
    string Id,
    string Kind,
    string Title,
    bool IsActive,
    bool TabClosed,
    string? AgentId = null);

public sealed record PluginProjectInfo(
    string Id,
    string Name,
    string Path,
    string? Color,
    string DeviceKey = "local",
    string LocationKind = "local",
    string? SshHost = null,
    string? RemoteHost = null,
    bool IsHidden = false,
    IReadOnlyList<PluginProjectItemInfo>? Items = null,
    /// <summary>Directories of the project's branch workspaces; a session running in one belongs to the project.</summary>
    IReadOnlyList<string>? WorkspacePaths = null)
{
    /// <summary>A built-in icon reference, if configured, for the permission-gated project list.</summary>
    public string? Icon { get; init; }
}

public sealed record PluginProjectGroupInfo(
    string Id,
    string Name,
    string? Color,
    bool MergeWorkspaces,
    IReadOnlyList<string> ProjectIds);

/// <summary>The projects as plugins see them; implemented by the app (the plugin layer does not know its project service).</summary>
public interface IPluginProjectContext
{
    PluginProjectInfo? Current { get; }
    IReadOnlyList<PluginProjectInfo> All { get; }
    IReadOnlyList<PluginProjectGroupInfo> Groups => [];
    event EventHandler? CurrentChanged;
    /// <summary>Project list or group snapshot changed. Consumers can refresh both lists.</summary>
    event EventHandler? ProjectsChanged { add { } remove { } }
    void SelectProject(string projectId) { }
    void SetProjectHidden(string projectId, bool hidden) { }
    void ActivateItem(string itemId) { }
}

/// <summary>No projects: for tests and for running plugins without the app.</summary>
public sealed class NoProjects : IPluginProjectContext
{
    public PluginProjectInfo? Current => null;
    public IReadOnlyList<PluginProjectInfo> All => [];
    public event EventHandler? CurrentChanged { add { } remove { } }
    public event EventHandler? ProjectsChanged { add { } remove { } }
}
