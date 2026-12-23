using Octopus.Agents.Jobs;
using Octopus.App.Dialogs;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.Core.Agents;
using Octopus.Storage;
using Octopus.Terminal;

namespace Octopus.App.Settings.Agents;

/// <summary>Runs interactive or sudo agent jobs inside the embedded terminal modal.</summary>
public sealed class AwAgentJobTerminal(
    AwDialogCoordinator dialogs,
    ISettingsStore settings,
    AwUiDispatcher ui,
    ITerminalLaunchPlanner? planner = null,
    ITerminalConnectionFactory? terminals = null) : IAgentJobTerminal
{
    public Task<int?> RunAsync(AgentJobState job, AgentCommand command, CancellationToken cancellationToken)
    {
        if (planner is null || terminals is null) return Task.FromResult<int?>(null);
        return ui.InvokeAsync(() =>
        {
            if (dialogs.IsOpen) return Task.FromResult<int?>(null);
            var spec = planner.PlanAgent(command, null, settings.Current.Terminal.Shell);
            var titleKind = job.Kind switch
            {
                AgentJobKind.Install => AppLangResourceKind.SettingsInstallTerminalTitle,
                AgentJobKind.Switch => AppLangResourceKind.AgentJobTerminalSwitchTitle,
                AgentJobKind.Remove => AppLangResourceKind.AgentJobTerminalRemoveTitle,
                _ => AppLangResourceKind.SettingsUpdateTerminalTitle,
            };
            var title = AppLangResources.Format(titleKind, [job.Request.Definition.Name]);
            var hint = AppLangResources.Get(job.Request.Elevated
                ? AppLangResourceKind.SettingsInstallTerminalSudoHint
                : AppLangResourceKind.SettingsInstallTerminalHint);
            return dialogs.RunUpdateTerminalAsync(title, hint, spec, terminals, ui, cancellationToken);
        }, cancellationToken);
    }
}
