using AwA.Arc.Dock;
using AwAUI.UI;
using Octopus.Core.Projects;

namespace Octopus.App.Workspace;

/// <summary>
/// Center dock layout controller for one Bot workspace: hosts live bot chat tabs and editable bot home files
/// (<c>SOUL.md</c>, <c>MEMORY.md</c>) with split-right and warm agent tab preservation.
/// 1:1 AwAUI counterpart of <c>BotDockController</c>.
/// </summary>
public sealed class AwBotDockController : IDisposable
{
    private readonly Project _backingProject;
    private readonly AwProjectDockController _inner;
    private bool _disposed;

    public AwBotDockController(
        string botId,
        string botName,
        string botHomePath,
        IAwTabContentRegistry registry,
        AwCloseConfirmation? confirmation = null,
        Func<ProjectItem?>? newChatFactory = null,
        AwWarmAgentDocking? warmDocking = null,
        string? initialDockLayout = null,
        Action<string?>? onLayoutSaved = null,
        string? remoteHost = null)
    {
        BotId = botId;
        _backingProject = new Project
        {
            Id = "bot:" + botId,
            Name = botName,
            Path = botHomePath,
            DockLayout = initialDockLayout,
            RemoteHost = string.IsNullOrWhiteSpace(remoteHost) ? null : remoteHost.Trim(),
        };
        _inner = new AwProjectDockController(
            _backingProject,
            registry,
            confirmation,
            newChatFactory,
            warmDocking,
            onLayoutSaved: onLayoutSaved,
            hideSessionTabsOnClose: false);
    }

    public string BotId { get; }

    public string BotName => _backingProject.Name;

    public string BotHomePath => _backingProject.Path;

    public Project BackingProject => _backingProject;

    public DockWorkspace Workspace => _inner.Workspace;

    public AwWarmAgentDocking WarmDocking => _inner.WarmDocking;

    public DockPane? ActivePane => _inner.ActivePane;

    public IReadOnlyDictionary<string, DockPane> Panes => _inner.Panes;

    public int PaneCount => _inner.PaneCount;

    public int DeferredPaneCount => _inner.DeferredPaneCount;

    public bool IsProjectVisible => _inner.IsProjectVisible;

    public void SetProjectVisible(bool visible) => _inner.SetProjectVisible(visible);

    public bool IsPaneDeferred(string itemId) => _inner.IsPaneDeferred(itemId);

    public string SaveLayout() => _inner.SaveLayout();

    public void HydrateVisiblePanes() => _inner.HydrateVisiblePanes();

    public bool HydratePane(DockPane pane) => _inner.HydratePane(pane);

    public event EventHandler? Changed
    {
        add => _inner.Changed += value;
        remove => _inner.Changed -= value;
    }

    public event EventHandler<DockPane>? PaneRevealRequested
    {
        add => _inner.PaneRevealRequested += value;
        remove => _inner.PaneRevealRequested -= value;
    }

    internal event EventHandler<bool>? VisibilityChanged
    {
        add => _inner.VisibilityChanged += value;
        remove => _inner.VisibilityChanged -= value;
    }

    public void UpdateMetadata(string? botName, string? botHomePath)
    {
        if (!string.IsNullOrWhiteSpace(botName))
        {
            _backingProject.Name = botName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(botHomePath))
        {
            _backingProject.Path = botHomePath.Trim();
        }
    }

    public DockPane OpenChatTab(
        string chatId,
        string title,
        string? agentId = "claude",
        bool activate = true,
        string? workingDirectory = null,
        string? acpSessionId = null) =>
        _inner.OpenItem(
            new ProjectItem
            {
                Id = chatId,
                Kind = ProjectItemKind.Agent,
                Title = title,
                AgentId = agentId,
                WorkingDirectory = !string.IsNullOrWhiteSpace(workingDirectory) ? workingDirectory : _backingProject.Path,
                AcpSessionId = string.IsNullOrWhiteSpace(acpSessionId) ? null : acpSessionId,
            },
            activate);

    public DockPane OpenHomeFileTab(string fileId, string fileName, bool activate = true, string? filePath = null) =>
        _inner.OpenItem(
            new ProjectItem
            {
                Id = fileId,
                Kind = ProjectItemKind.File,
                Title = fileName,
                FilePath = !string.IsNullOrWhiteSpace(filePath)
                    ? filePath
                    : JoinHomePath(_backingProject.Path, fileName, _backingProject.RemoteHost is not null),
            },
            activate);

    private static string JoinHomePath(string homePath, string fileName, bool isRemote)
    {
        if (!isRemote)
        {
            return Path.Combine(homePath, fileName);
        }

        var normalizedFile = fileName.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrWhiteSpace(homePath))
        {
            return normalizedFile;
        }

        var normalizedHome = homePath.Replace('\\', '/');
        if (normalizedHome == "/")
        {
            return "/" + normalizedFile;
        }

        return $"{normalizedHome.TrimEnd('/')}/{normalizedFile}";
    }

    public bool ActivateTab(string itemId) => _inner.ActivateTab(itemId);

    public bool CanSplitGroup => _inner.CanSplitGroup;

    public bool SplitRight(string? paneId = null) => _inner.SplitRight(paneId);

    public bool SplitDown(string? paneId = null) => _inner.SplitDown(paneId);

    public Task<bool> CloseTabAsync(string itemId, bool force = false) => _inner.CloseTabAsync(itemId, force);

    public Node? DetachToWindow(string itemId, Node placeholder) => _inner.DetachToWindow(itemId, placeholder);

    public void ReattachFromWindow(string itemId, Node? content) => _inner.ReattachFromWindow(itemId, content);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _inner.Dispose();
    }
}
