using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;

namespace Octopus.App.Runtime;

public sealed partial class AwWorkbenchRuntime
{
    private readonly HashSet<string> _dismissedTeamBanners = new(StringComparer.Ordinal);
    private ITeamConfigService? _subscribedTeamConfig;
    private string? _pendingTeamTrustKey;
    private string? _pendingTeamTrustHash;
    private string? _pendingTeamDismissToken;
    private string? _pendingRunConfigTrustHash;

    public bool ShowTeamConfigBanner { get; private set; }

    public bool ShowTeamConfigTrustAction { get; private set; }

    public string TeamConfigBannerText { get; private set; } = string.Empty;

    private void SubscribeTeamConfig()
    {
        _subscribedTeamConfig = ResolveTeamConfigService();
        _subscribedTeamConfig?.Changed += OnTeamConfigChanged;
        SidebarState.ProjectExportTeamConfigRequested += OnSidebarProjectExportTeamConfigRequested;
        ExplorerState.RunConfigs.OnTrustTeamConfig = OnRunConfigsTrustTeamConfig;
        ExplorerState.RunConfigs.OnExportTeamConfig = OnRunConfigsExportTeamConfig;
    }

    private void UnsubscribeTeamConfig()
    {
        _subscribedTeamConfig?.Changed -= OnTeamConfigChanged;
        _subscribedTeamConfig = null;
        SidebarState.ProjectExportTeamConfigRequested -= OnSidebarProjectExportTeamConfigRequested;
        ExplorerState.RunConfigs.OnTrustTeamConfig = null;
        ExplorerState.RunConfigs.OnExportTeamConfig = null;
    }

    private static ITeamConfigService? ResolveTeamConfigService() =>
        AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<ITeamConfigService>() : null;

    private void OnTeamConfigChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            SyncRunConfigsForCurrentProject();
            RefreshTeamConfigBanner();
            NotifyStateChanged();
        });
    }

    public void RefreshTeamConfigBanner()
    {
        var teamConfig = ResolveTeamConfigService();
        var project = _projects.Current;
        if (teamConfig is null || SidebarState.IsBotMode || project is null || !ProjectLocation.IsOnThisComputer(project))
        {
            HideTeamConfigBanner();
            return;
        }

        var activePath = !string.IsNullOrWhiteSpace(ExplorerState.ProjectPath)
            ? ExplorerState.ProjectPath
            : project.Path;
        var loaded = teamConfig.Load(project, activePath);
        if (!loaded.Exists || !loaded.IsValid)
        {
            HideTeamConfigBanner();
            return;
        }

        if (loaded.RequiresTrust
            && !string.IsNullOrWhiteSpace(loaded.TrustKey)
            && !string.IsNullOrWhiteSpace(loaded.ExecutableHash))
        {
            var token = $"trust:{loaded.TrustKey}:{loaded.ExecutableHash}";
            if (_dismissedTeamBanners.Contains(token))
            {
                HideTeamConfigBanner();
                return;
            }

            _pendingTeamTrustKey = loaded.TrustKey;
            _pendingTeamTrustHash = loaded.ExecutableHash;
            _pendingTeamDismissToken = token;
            var summary = AppLangResources.Format(
                AppLangResourceKind.TeamConfigTrustBannerSummary,
                loaded.ExecutableMcpCount,
                loaded.ExecutableRunConfigCount);
            if (loaded.HasSecretWarnings)
            {
                summary += " " + AppLangResources.Get(AppLangResourceKind.TeamConfigTrustBannerSecretSuffix);
            }

            TeamConfigBannerText = summary;
            ShowTeamConfigTrustAction = true;
            ShowTeamConfigBanner = true;
            return;
        }

        if (loaded.HasSecretWarnings && !string.IsNullOrWhiteSpace(loaded.TrustKey))
        {
            var warnCount = loaded.Warnings.Count(static w => w.Kind == TeamConfigWarningKind.SecretDetected);
            var token = $"secret:{loaded.TrustKey}:{loaded.FilePath}:{warnCount}";
            if (_dismissedTeamBanners.Contains(token))
            {
                HideTeamConfigBanner();
                return;
            }

            _pendingTeamTrustKey = null;
            _pendingTeamTrustHash = null;
            _pendingTeamDismissToken = token;
            TeamConfigBannerText = AppLangResources.Get(AppLangResourceKind.TeamConfigSecretIgnoredBanner);
            ShowTeamConfigTrustAction = false;
            ShowTeamConfigBanner = true;
            return;
        }

        HideTeamConfigBanner();
    }

    public void TrustTeamConfig()
    {
        if (_disposed)
        {
            return;
        }

        var teamConfig = ResolveTeamConfigService();
        if (teamConfig is null
            || string.IsNullOrWhiteSpace(_pendingTeamTrustKey)
            || string.IsNullOrWhiteSpace(_pendingTeamTrustHash))
        {
            return;
        }

        teamConfig.ApproveTrust(_pendingTeamTrustKey, _pendingTeamTrustHash);
        SyncRunConfigsForCurrentProject();
        RefreshTeamConfigBanner();
        NotifyStateChanged();
    }

    public void DismissTeamConfigBanner()
    {
        if (_disposed)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(_pendingTeamDismissToken))
        {
            _dismissedTeamBanners.Add(_pendingTeamDismissToken);
        }

        HideTeamConfigBanner();
        NotifyStateChanged();
    }

    private void HideTeamConfigBanner()
    {
        ShowTeamConfigBanner = false;
        ShowTeamConfigTrustAction = false;
        TeamConfigBannerText = string.Empty;
        _pendingTeamTrustKey = null;
        _pendingTeamTrustHash = null;
        _pendingTeamDismissToken = null;
    }

    private void SyncRunConfigsTeamTrust(Project project, ITeamConfigService? teamConfig)
    {
        var runConfigs = ExplorerState.RunConfigs;
        var loaded = teamConfig?.Load(project, runConfigs.TargetWorkspacePath);
        if (loaded is { RequiresTrust: true, ExecutableRunConfigCount: > 0 })
        {
            runConfigs.ShowUntrustedTeamNotice = true;
            runConfigs.UntrustedTeamRunConfigCount = loaded.ExecutableRunConfigCount;
            runConfigs.UntrustedTeamNoticeText = AppLangResources.Format(
                AppLangResourceKind.TeamConfigPendingTrustHint,
                loaded.ExecutableRunConfigCount);
            _pendingRunConfigTrustHash = loaded.ExecutableHash;
        }
        else
        {
            runConfigs.ShowUntrustedTeamNotice = false;
            runConfigs.UntrustedTeamRunConfigCount = 0;
            runConfigs.UntrustedTeamNoticeText = string.Empty;
            _pendingRunConfigTrustHash = null;
        }
    }

    private void OnRunConfigsTrustTeamConfig()
    {
        if (_disposed)
        {
            return;
        }

        var project = _projects.Current;
        var teamConfig = ResolveTeamConfigService();
        if (project is null || teamConfig is null || string.IsNullOrWhiteSpace(_pendingRunConfigTrustHash))
        {
            return;
        }

        teamConfig.ApproveTrust(project, _pendingRunConfigTrustHash);
        SyncRunConfigsForCurrentProject();
        RefreshTeamConfigBanner();
        NotifyStateChanged();
    }

    private void OnSidebarProjectExportTeamConfigRequested(object? sender, AwProjectChipItem chip) =>
        _ = ExportProjectTeamConfigAsync(chip.Id);

    /// <summary>Previews and exports <c>.octopus/team.json</c> for a local project after user confirmation.</summary>
    public async Task<TeamConfigExportResult?> ExportProjectTeamConfigAsync(string projectId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var teamConfig = ResolveTeamConfigService();
        var project = _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (teamConfig is null || project is null || !ProjectLocation.IsOnThisComputer(project))
        {
            return null;
        }

        var preview = await teamConfig.PreviewExportAsync(project, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (_disposed)
        {
            return null;
        }

        var summary = AppLangResources.Format(
            AppLangResourceKind.TeamConfigExportCountsSummary,
            preview.AgentDefaultCount,
            preview.McpServerCount,
            preview.RunConfigCount);
        var details = $"{preview.TargetPath}\n\n{summary}";
        if (preview.StrippedSecretCount > 0)
        {
            details += "\n" + AppLangResources.Format(AppLangResourceKind.TeamConfigExportStrippedSecrets, preview.StrippedSecretCount);
        }

        if (preview.StrippedPathCount > 0)
        {
            details += "\n" + AppLangResources.Format(AppLangResourceKind.TeamConfigExportStrippedPaths, preview.StrippedPathCount);
        }

        var confirmed = await Dialogs.ConfirmAsync(
            AppLangResources.Get(AppLangResourceKind.TeamConfigExportPreviewTitle),
            details,
            AppLangResources.Get(AppLangResourceKind.TeamConfigExportConfirm),
            ct: cancellationToken).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return null;
        }

        var result = await teamConfig.ExportAsync(project, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (_disposed)
        {
            return result;
        }

        if (result.Success)
        {
            var msg = AppLangResources.Format(AppLangResourceKind.TeamConfigExportSuccess, result.TargetPath ?? string.Empty);
            if (result.Preview is { StrippedSecretCount: > 0 } exportedPreview)
            {
                msg += " " + AppLangResources.Format(AppLangResourceKind.TeamConfigExportStrippedSecrets, exportedPreview.StrippedSecretCount);
            }

            NoticeRaised?.Invoke(this, msg);
        }
        else if (!string.IsNullOrWhiteSpace(result.Error))
        {
            NoticeRaised?.Invoke(this, result.Error);
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            SyncRunConfigsForCurrentProject();
            RefreshTeamConfigBanner();
            NotifyStateChanged();
        });
        return result;
    }

    private void OnRunConfigsExportTeamConfig() => _ = ExportRunConfigsTeamConfigAsync();

    public async Task<TeamConfigExportResult?> ExportRunConfigsTeamConfigAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return null;
        }

        var project = _projects.Current;
        var teamConfig = ResolveTeamConfigService();
        if (project is null || !ProjectLocation.IsOnThisComputer(project) || teamConfig is null)
        {
            return null;
        }

        var workspaceRoot = !string.IsNullOrWhiteSpace(ExplorerState.RunConfigs.TargetWorkspacePath)
            ? ExplorerState.RunConfigs.TargetWorkspacePath
            : project.Path;
        var result = await teamConfig.ExportAsync(
            project,
            new TeamConfigExportOptions { WorkspaceRootOverride = workspaceRoot },
            cancellationToken).ConfigureAwait(false);
        if (_disposed)
        {
            return result;
        }

        if (result.Success)
        {
            var msg = AppLangResources.Format(AppLangResourceKind.TeamConfigExportSuccess, result.TargetPath ?? string.Empty);
            if (result.Preview is { StrippedSecretCount: > 0 } preview)
            {
                msg += " " + AppLangResources.Format(AppLangResourceKind.TeamConfigExportStrippedSecrets, preview.StrippedSecretCount);
            }

            NoticeRaised?.Invoke(this, msg);
        }
        else if (!string.IsNullOrWhiteSpace(result.Error))
        {
            NoticeRaised?.Invoke(this, result.Error);
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            SyncRunConfigsForCurrentProject();
            RefreshTeamConfigBanner();
            NotifyStateChanged();
        });
        return result;
    }
}
