using Octopus.Core.Projects;

namespace Octopus.App.Services;

/// <summary>
/// The working directory a process for an item starts in. Shared by the GUI and terminal launch paths and by
/// account-selection preflight so they cannot disagree about a missing saved directory.
/// </summary>
public static class AgentLaunchPaths
{
    public static string EffectiveWorkingDirectory(Project project, ProjectItem item) =>
        EffectiveWorkingDirectory(project, item.WorkingDirectory);

    public static string EffectiveWorkingDirectory(Project project, string? workingDirectory)
    {
        var cwd = string.IsNullOrWhiteSpace(workingDirectory) ? project.Path : workingDirectory;
        // A deleted worktree directory falls back to the project root so restored tabs still open cleanly.
        if (ProjectLocation.IsOnThisComputer(project) && !Directory.Exists(cwd) && Directory.Exists(project.Path))
        {
            return project.Path;
        }
        return cwd;
    }
}
