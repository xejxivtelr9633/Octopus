using System.Text.Json;
using AwAUI;
using Octopus.App.Dialogs;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Xunit;

namespace Octopus.App.Tests;

public sealed class TeamConfigTrustBannerTests
{
    [Fact]
    public async Task Untrusted_team_config_shows_shell_and_run_config_banners_and_trust_enables_entries()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);
        var projectDir = await host.AddGitProjectAsync("team-trust-repo", ct);
        WriteTeamConfig(projectDir, """
            {
              "schemaVersion": 1,
              "mcpServers": [
                {
                  "name": "docs-mcp",
                  "transport": "stdio",
                  "command": "npx",
                  "args": ["-y", "docs-server"]
                }
              ],
              "runConfigurations": [
                {
                  "id": "team-dev",
                  "name": "Team Dev",
                  "command": "npm run dev"
                }
              ]
            }
            """);

        host.Runtime.RefreshTeamConfigBanner();
        host.Runtime.SyncRunConfigsForCurrentProject();

        Assert.True(host.Runtime.ShowTeamConfigBanner);
        Assert.True(host.Runtime.ShowTeamConfigTrustAction);
        Assert.Contains("1", host.Runtime.TeamConfigBannerText, StringComparison.Ordinal);
        Assert.DoesNotContain("{0}", host.Runtime.TeamConfigBannerText, StringComparison.Ordinal);
        Assert.DoesNotContain("{1}", host.Runtime.TeamConfigBannerText, StringComparison.Ordinal);

        // Untrusted team run config is withheld and RunConfigs shows the trust notice.
        Assert.True(host.Runtime.ExplorerState.RunConfigs.ShowUntrustedTeamNotice);
        Assert.DoesNotContain(host.Runtime.ExplorerState.RunConfigs.Configurations, c => c.Id == "team-dev");

        using var session = AwTestApp.Fresh();
        var shell = new OctopusAwShell { Runtime = host.Runtime };
        using var h = session.MountNode(shell, new Size(1280, 800));
        session.PumpFrames(2);

        Assert.NotNull(h.FindByAttribute("data-slot", "octopus-team-config-trust-bar"));
        Assert.NotNull(h.FindByAttribute("data-action", "team-config-trust"));

        // Clicking Trust approves the hash, hides both banners, and enables the team RunConfiguration.
        h.ClickAttribute("data-action", "team-config-trust");

        Assert.False(host.Runtime.ShowTeamConfigBanner);
        Assert.Null(h.FindByAttribute("data-slot", "octopus-team-config-trust-bar"));
        Assert.False(host.Runtime.ExplorerState.RunConfigs.ShowUntrustedTeamNotice);
        Assert.Contains(host.Runtime.ExplorerState.RunConfigs.Configurations, c => c.Id == "team-dev");
    }

    [Fact]
    public async Task Dismiss_hides_until_hash_changes_and_bot_mode_hides_banner()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);
        var projectDir = await host.AddGitProjectAsync("team-dismiss-repo", ct);
        WriteTeamConfig(projectDir, """
            {
              "schemaVersion": 1,
              "runConfigurations": [
                {
                  "id": "team-test",
                  "name": "Team Test",
                  "command": "dotnet test"
                }
              ]
            }
            """);

        host.Runtime.RefreshTeamConfigBanner();
        Assert.True(host.Runtime.ShowTeamConfigBanner);

        // Bot mode suppresses the project workspace trust banner.
        host.Runtime.SidebarState.EnterBotMode();
        Assert.False(host.Runtime.ShowTeamConfigBanner);

        host.Runtime.SidebarState.ExitBotMode();
        Assert.True(host.Runtime.ShowTeamConfigBanner);

        // Dismissing suppresses the banner for the current executable hash.
        host.Runtime.DismissTeamConfigBanner();
        Assert.False(host.Runtime.ShowTeamConfigBanner);

        host.Runtime.RefreshTeamConfigBanner();
        Assert.False(host.Runtime.ShowTeamConfigBanner);

        // Changing the executable command changes the hash, so the banner returns.
        WriteTeamConfig(projectDir, """
            {
              "schemaVersion": 1,
              "runConfigurations": [
                {
                  "id": "team-test",
                  "name": "Team Test",
                  "command": "dotnet test --configuration Release"
                }
              ]
            }
            """);
        host.Runtime.RefreshTeamConfigBanner();
        Assert.True(host.Runtime.ShowTeamConfigBanner);
    }

    [Fact]
    public async Task Secret_only_warning_hides_trust_action_and_export_writes_team_json()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);
        var projectDir = await host.AddGitProjectAsync("team-secret-repo", ct);
        WriteTeamConfig(projectDir, """
            {
              "schemaVersion": 1,
              "runConfigurations": [
                {
                  "id": "team-build",
                  "name": "Build",
                  "command": "dotnet build",
                  "env": {
                    "OPENAI_API_KEY": "sk-proj-1234567890abcdef1234567890abcdef"
                  }
                }
              ]
            }
            """);

        host.Runtime.RefreshTeamConfigBanner();
        Assert.True(host.Runtime.ShowTeamConfigBanner);
        Assert.True(host.Runtime.ShowTeamConfigTrustAction);
        Assert.Contains(
            AppLangResources.Get(AppLangResourceKind.TeamConfigTrustBannerSecretSuffix),
            host.Runtime.TeamConfigBannerText,
            StringComparison.Ordinal);

        // After trusting, the secret-ignored warning banner stays visible without the Trust button.
        host.Runtime.TrustTeamConfig();
        Assert.True(host.Runtime.ShowTeamConfigBanner);
        Assert.False(host.Runtime.ShowTeamConfigTrustAction);
        Assert.Equal(
            AppLangResources.Get(AppLangResourceKind.TeamConfigSecretIgnoredBanner),
            host.Runtime.TeamConfigBannerText);

        // Exporting team config from RunConfigs writes .octopus/team.json and raises a notice.
        string? notice = null;
        host.Runtime.NoticeRaised += (_, msg) => notice = msg;
        var exportResult = await host.Runtime.ExportRunConfigsTeamConfigAsync(ct);
        Assert.NotNull(exportResult);
        Assert.True(exportResult!.Success);
        Assert.True(File.Exists(Path.Combine(projectDir, ".octopus", "team.json")));
        Assert.NotNull(notice);
        Assert.DoesNotContain("{0}", notice!, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(projectDir, ".octopus", "team.json"), ct));
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
    }

    [Fact]
    public async Task Sidebar_project_export_team_config_previews_and_writes_on_confirm()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);
        var projectDir = await host.AddGitProjectAsync("team-sidebar-export", ct);
        var project = Assert.Single(host.Runtime.ProjectService.Projects);

        var exportTask = host.Runtime.ExportProjectTeamConfigAsync(project.Id, ct);
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (host.Runtime.Dialogs.ActiveKind != AwDialogKind.Confirm && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(5, ct);
        }

        Assert.Equal(AwDialogKind.Confirm, host.Runtime.Dialogs.ActiveKind);
        var confirm = Assert.IsType<AwConfirmDialogRequest>(host.Runtime.Dialogs.ActivePayload);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.TeamConfigExportPreviewTitle), confirm.Title);
        Assert.DoesNotContain("{0}", confirm.Message, StringComparison.Ordinal);
        host.Runtime.Dialogs.Complete(true);

        var result = await exportTask;
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.True(File.Exists(Path.Combine(projectDir, ".octopus", "team.json")));
    }

    private static void WriteTeamConfig(string projectDir, string json)
    {
        var dir = Path.Combine(projectDir, ".octopus");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "team.json"), json);
    }
}
