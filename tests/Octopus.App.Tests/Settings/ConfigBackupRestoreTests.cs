using System.IO.Compression;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Settings.General;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Mcp;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Settings;

public sealed class ConfigBackupRestoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "octopus-ui-backup-tests-" + Guid.NewGuid().ToString("N"));

    public ConfigBackupRestoreTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [AvaloniaFact]
    public async Task General_page_exports_previews_and_restores_backup_with_reauth_checklist()
    {
        var ct = TestContext.Current.CancellationToken;
        var secrets = AppHost.Get<ISecretStore>();
        await secrets.SetAsync("Octopus/providers", "provider:p1", "sk-ui-secret-do-not-export", ct);

        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s =>
        {
            s.Appearance.Theme = "dark";
            s.Agents.McpServers.Add(new McpServerRecord
            {
                Id = "m-ui",
                Name = "github",
                Transport = McpTransportKinds.Stdio,
                Command = "npx",
                Env = new Dictionary<string, string> { ["GITHUB_TOKEN"] = "ghp_ui_secret_token" },
            });
        });

        var projects = AppHost.Get<IProjectStore>();
        await projects.SaveAsync(new ProjectsDocument
        {
            ActiveProjectId = "p-ui",
            Projects =
            [
                new Project { Id = "p-ui", Name = "Octopus", Path = "/tmp/octopus", SshHost = "prod-ssh" },
            ],
        }, ct);

        AppHost.Get<IProviderStore>().Update(d => d.Providers.Add(new ModelProviderRecord
        {
            Id = "p1",
            Name = "Gateway",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gw.example.com",
        }));

        AppHost.Get<IAccountStore>().Update(d => d.Accounts.Add(new AgentAccountRecord
        {
            Id = "work",
            AgentId = "claude",
            Label = "Work",
            Origin = AccountOrigin.Managed,
            Identity = "dev@example.com",
        }));

        AppHost.Get<IBotStore>().Update(d => d.Bots.Add(new BotDefinition
        {
            Id = "bot-ui",
            Name = "Helper",
            Slug = "helper",
            Connectors = [new BotConnectorBinding { Id = "c1", AppId = "github", DisplayName = "GitHub", AuthMode = "bearer", HasSecret = true }],
        }));

        AppHost.Get<ISandboxStore>().Update(d => d.Profiles.Add(new SandboxProfile
        {
            Id = "sb-ui",
            Name = "Cloud",
            ProviderKind = SandboxProviderKind.OpenSandbox,
            Endpoint = "https://sb.example.com",
            HasSecret = true,
        }));

        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins["org.demo"] = new PluginRecord { Enabled = true });

        var general = AppHost.Get<GeneralSettingsViewModel>();
        var view = new GeneralPageView { DataContext = general };
        var window = new Window { Width = 1000, Height = 900, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var backupPath = Path.Combine(_tempDir, "ui-backup.zip");
        var picker = AppHost.Get<FakePickerService>();
        picker.SavePath = backupPath;

        await general.ExportBackupCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(File.Exists(backupPath));
        Assert.True(general.HasBackupNotice);
        Assert.False(general.HasBackupError);

        // Verify raw archive contains zero secrets.
        using (var zip = ZipFile.OpenRead(backupPath))
        {
            foreach (var entry in zip.Entries)
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                var text = await reader.ReadToEndAsync(ct);
                Assert.DoesNotContain("sk-ui-secret-do-not-export", text);
                Assert.DoesNotContain("ghp_ui_secret_token", text);
                Assert.DoesNotContain("octo-secret://", text);
            }
        }

        // Mutate live stores to verify restore brings back the backed-up state.
        settings.Update(s =>
        {
            s.Appearance.Theme = "light";
            s.Agents.McpServers.Clear();
        });
        await projects.SaveAsync(new ProjectsDocument(), ct);
        AppHost.Get<IProviderStore>().Update(d => d.Providers.Clear());

        picker.File = backupPath;
        await general.SelectBackupForImportCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(general.HasPendingBackup);
        Assert.True(view.FindControl<Border>("ImportPreviewCard")!.IsVisible);
        Assert.Contains("1 projects", general.PendingBackupCountsText);
        Assert.Contains("1 providers", general.PendingBackupCountsText);
        Assert.True(general.HasPendingDeviceIds);
        Assert.True(general.HasPendingReauth);

        general.SelectedRestoreMode = GeneralSettingsViewModel.RestoreModeOverwrite;
        await general.ConfirmRestoreCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.False(general.HasPendingBackup);
        Assert.False(general.HasBackupError);
        Assert.True(general.HasPostRestoreChecklist);
        Assert.True(view.FindControl<Border>("PostRestoreChecklistCard")!.IsVisible);
        Assert.Equal("dark", settings.Current.Appearance.Theme);
        Assert.Single((await projects.LoadAsync(ct)).Projects);
        Assert.Single(AppHost.Get<IProviderStore>().Current.Providers);
        Assert.Contains(general.PostRestoreChecklist, i => i.Category == "Provider" && i.Id == "p1");
        Assert.Contains(general.PostRestoreChecklist, i => i.Category == "Account" && i.Id == "claude:work");
        Assert.Contains(general.PostRestoreChecklist, i => i.Category == "Host" && i.Id == "ssh:prod-ssh");
        Assert.Contains(general.PostRestoreChecklist, i => i.Category == "Connector" && i.Id == "bot-ui:c1");
        Assert.Contains(general.PostRestoreChecklist, i => i.Category == "Sandbox" && i.Id == "sb-ui");
        Assert.Contains(general.PostRestoreChecklist, i => i.Category == "McpServer" && i.Id == "m-ui");

        window.Close();
    }

    [AvaloniaFact]
    public async Task General_page_rejects_corrupt_backup_and_preserves_live_settings()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Appearance.Theme = "light");

        var corruptPath = Path.Combine(_tempDir, "corrupt.zip");
        await File.WriteAllTextAsync(corruptPath, "corrupt-payload", ct);

        var general = AppHost.Get<GeneralSettingsViewModel>();
        await general.InspectBackupFileAsync(corruptPath);
        Dispatcher.UIThread.RunJobs();

        Assert.False(general.HasPendingBackup);
        Assert.True(general.HasBackupError);
        Assert.Equal("light", settings.Current.Appearance.Theme);
    }
}
