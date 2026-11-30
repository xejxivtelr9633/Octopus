using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.Workspace;

/// <summary>
/// The surface a tab actually opens with. Shared by the tab registry and account-selection preflight so a saved
/// item with no explicit surface is predicted exactly as it will be started.
/// </summary>
public static class AgentTabSurface
{
    public static AgentSurface Resolve(
        Project project,
        ProjectItem item,
        AgentDefinition? definition,
        bool canUseSandboxGui = true)
    {
        if (ProjectLocation.IsOnRemoteHost(project))
        {
            return item.Kind == ProjectItemKind.Agent && item.Surface == AgentSurface.Gui
                ? AgentSurface.Gui
                : AgentSurface.Terminal;
        }
        if (item.Kind == ProjectItemKind.Agent
            && item.Surface == AgentSurface.Gui
            && !string.IsNullOrWhiteSpace(item.AgentId)
            && definition?.SupportsAcp == true
            && canUseSandboxGui)
        {
            return AgentSurface.Gui;
        }
        return AgentSurface.Terminal;
    }
}
