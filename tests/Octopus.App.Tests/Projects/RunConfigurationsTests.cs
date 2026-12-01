using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.RunConfigs;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Projects;

public class RunConfigurationsTests
{
    private static MainWindow OpenWindow()
    {
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private sealed class TempAppPathsForTest : IAppPaths, IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("octopus-runconfig-test-").FullName;
        public string DataDirectory => Path.Combine(_root, "data");
        public string CacheDirectory => Path.Combine(_root, "cache");
        public string ProjectsFile => Path.Combine(DataDirectory, "projects.json");

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Saving_DevServer_and_UnitTests_persists_across_store_reload_and_keeps_secrets_in_secret_store()
    {
        using var appPaths = new TempAppPathsForTest();
        using var projectDir = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(projectDir.Path, "apps", "web"));

        var jsonStore = new JsonProjectStore(appPaths);
        var secrets = new MemorySecretStore();
        var pathComparer = new PathComparer(ignoreCase: !OperatingSystem.IsLinux());
        var settings = new InMemorySettingsStore();
        var projectService = new ProjectService(jsonStore, pathComparer, settings, secrets);
        await projectService.LoadAsync();

        var project = projectService.AddProject(projectDir.Path, "MyApp");
        var opener = AppHost.Get<IItemOpener>();
        var runConfigService = new RunConfigurationService(projectService, opener, secrets);

        var devConfig = new ProjectRunConfiguration
        {
            Name = "Dev server",
            Command = "npm run dev",
            WorkingDirectory = "apps/web",
            Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["PORT"] = "5173" },
            SecretEnvKeys = ["DEV_API_SECRET"],
        };
        var testConfig = new ProjectRunConfiguration
        {
            Name = "Unit tests",
            Command = "npm test",
            WorkingDirectory = null,
            Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI"] = "true" },
            SecretEnvKeys = ["TEST_TOKEN"],
        };

        await runConfigService.SaveAsync(
            project,
            devConfig,
            new Dictionary<string, string?> { ["DEV_API_SECRET"] = "super-secret-dev-value-123" },
            TestContext.Current.CancellationToken);

        await runConfigService.SaveAsync(
            project,
            testConfig,
            new Dictionary<string, string?> { ["TEST_TOKEN"] = "super-secret-test-value-456" },
            TestContext.Current.CancellationToken);

        // Secret values must NEVER appear in projects.json.
        var jsonText = await File.ReadAllTextAsync(appPaths.ProjectsFile, TestContext.Current.CancellationToken);
        Assert.Contains("Dev server", jsonText, StringComparison.Ordinal);
        Assert.Contains("npm run dev", jsonText, StringComparison.Ordinal);
        Assert.Contains("Unit tests", jsonText, StringComparison.Ordinal);
        Assert.Contains("npm test", jsonText, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-dev-value-123", jsonText, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-test-value-456", jsonText, StringComparison.Ordinal);

        // Reload via a fresh ProjectService backed by the same projects.json and ISecretStore.
        var reloadedService = new ProjectService(new JsonProjectStore(appPaths), pathComparer, settings, secrets);
        await reloadedService.LoadAsync();

        var reloadedProject = Assert.Single(reloadedService.Projects);
        // Opening/reloading a project must NOT auto-run any command or leave terminal items.
        Assert.Empty(reloadedProject.Items);
        Assert.Empty(AppHost.Get<FakeTerminalConnectionFactory>().Started);

        Assert.Equal(2, reloadedProject.RunConfigurations.Count);
        var loadedDev = reloadedProject.RunConfigurations[0];
        var loadedTest = reloadedProject.RunConfigurations[1];
        Assert.Equal("Dev server", loadedDev.Name);
        Assert.Equal("npm run dev", loadedDev.Command);
        Assert.Equal("apps/web", loadedDev.WorkingDirectory);
        Assert.Equal("5173", loadedDev.Env["PORT"]);
        Assert.Equal(["DEV_API_SECRET"], loadedDev.SecretEnvKeys);

        Assert.Equal("Unit tests", loadedTest.Name);
        Assert.Equal("npm test", loadedTest.Command);
        Assert.Null(loadedTest.WorkingDirectory);
        Assert.Equal("true", loadedTest.Env["CI"]);
        Assert.Equal(["TEST_TOKEN"], loadedTest.SecretEnvKeys);

        // Secrets live in ISecretStore.
        var storedDevSecret = await secrets.GetAsync(
            RunConfigSecrets.SecretServiceName,
            RunConfigSecrets.SecretName(reloadedProject.Id, loadedDev.Id, "DEV_API_SECRET"),
            TestContext.Current.CancellationToken);
        var storedTestSecret = await secrets.GetAsync(
            RunConfigSecrets.SecretServiceName,
            RunConfigSecrets.SecretName(reloadedProject.Id, loadedTest.Id, "TEST_TOKEN"),
            TestContext.Current.CancellationToken);
        Assert.Equal("super-secret-dev-value-123", storedDevSecret);
        Assert.Equal("super-secret-test-value-456", storedTestSecret);
    }

    [AvaloniaFact]
    public async Task Launching_from_main_workspace_vs_active_worktree_uses_active_cwd_and_injects_secrets()
    {
        var window = OpenWindow();
        try
        {
            using var mainDir = new TempDirectory();
            using var worktreeDir = new TempDirectory();
            var mainWebDir = Directory.CreateDirectory(Path.Combine(mainDir.Path, "apps", "web")).FullName;
            var wtWebDir = Directory.CreateDirectory(Path.Combine(worktreeDir.Path, "apps", "web")).FullName;

            var projects = AppHost.Get<IProjectService>();
            var runConfigs = AppHost.Get<IRunConfigurationService>();
            var fakeTerminals = AppHost.Get<FakeTerminalConnectionFactory>();

            var project = projects.AddProject(mainDir.Path, "WebRepo");
            var worktree = projects.AddWorkspace(project, new ProjectWorkspace
            {
                Name = "feat/auth",
                Branch = "feat/auth",
                Path = worktreeDir.Path,
            });

            var devConfig = await runConfigs.SaveAsync(
                project,
                new ProjectRunConfiguration
                {
                    Name = "Dev server",
                    Command = "npm run dev",
                    WorkingDirectory = "apps/web",
                    Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["NODE_ENV"] = "development" },
                    SecretEnvKeys = ["API_KEY"],
                },
                new Dictionary<string, string?> { ["API_KEY"] = "secret-key-main-or-wt" },
                TestContext.Current.CancellationToken);

            var testConfig = await runConfigs.SaveAsync(
                project,
                new ProjectRunConfiguration
                {
                    Name = "Unit tests",
                    Command = "npm test",
                    WorkingDirectory = null,
                },
                cancellationToken: TestContext.Current.CancellationToken);

            // 1. Launch from main workspace (no active worktree item).
            var mainItem = await runConfigs.LaunchAsync(project, devConfig, cancellationToken: TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();

            Assert.NotNull(mainItem);
            Assert.Null(mainItem!.WorkspaceId);
            Assert.Equal(Path.GetFullPath(mainWebDir), mainItem.WorkingDirectory);
            Assert.Single(fakeTerminals.Started);
            var mainSpec = fakeTerminals.Started[0];
            Assert.Equal(Path.GetFullPath(mainWebDir), mainSpec.WorkingDirectory);
            Assert.Contains("npm run dev", string.Join(' ', mainSpec.Arguments));
            Assert.Equal("development", mainSpec.Environment["NODE_ENV"]);
            Assert.Equal("secret-key-main-or-wt", mainSpec.Environment["API_KEY"]);

            // 2. Switch active item into the worktree and launch Unit tests + Dev server.
            var wtShell = AppHost.Get<IItemOpener>().OpenTerminal(worktree.Id)!;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(wtShell.Id, project.ActiveItemId);

            var wtTestItem = await runConfigs.LaunchAsync(project, testConfig, cancellationToken: TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(wtTestItem);
            Assert.Equal(worktree.Id, wtTestItem!.WorkspaceId);
            Assert.Equal(Path.GetFullPath(worktreeDir.Path), wtTestItem.WorkingDirectory);
            var wtTestSpec = fakeTerminals.Started[^1];
            Assert.Equal(Path.GetFullPath(worktreeDir.Path), wtTestSpec.WorkingDirectory);
            Assert.Contains("npm test", string.Join(' ', wtTestSpec.Arguments));

            var wtDevItem = await runConfigs.LaunchAsync(project, devConfig, cancellationToken: TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(wtDevItem);
            Assert.Equal(worktree.Id, wtDevItem!.WorkspaceId);
            Assert.Equal(Path.GetFullPath(wtWebDir), wtDevItem.WorkingDirectory);
            var wtDevSpec = fakeTerminals.Started[^1];
            Assert.Equal(Path.GetFullPath(wtWebDir), wtDevSpec.WorkingDirectory);
            Assert.Contains("npm run dev", string.Join(' ', wtDevSpec.Arguments));
            Assert.Equal("secret-key-main-or-wt", wtDevSpec.Environment["API_KEY"]);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Relative_working_directory_cannot_escape_worktree_or_project_root()
    {
        using var mainDir = new TempDirectory();
        var projects = AppHost.Get<IProjectService>();
        var runConfigs = AppHost.Get<IRunConfigurationService>();
        var project = projects.AddProject(mainDir.Path, "EscapeTest");

        await Assert.ThrowsAsync<ArgumentException>(() => runConfigs.SaveAsync(
            project,
            new ProjectRunConfiguration
            {
                Name = "Escape",
                Command = "ls",
                WorkingDirectory = "../outside",
            },
            cancellationToken: TestContext.Current.CancellationToken));

        await Assert.ThrowsAsync<ArgumentException>(() => runConfigs.SaveAsync(
            project,
            new ProjectRunConfiguration
            {
                Name = "Rooted",
                Command = "ls",
                WorkingDirectory = "/etc",
            },
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.False(RunConfigurationPaths.TryResolveWorkingDirectory(mainDir.Path, "sub/../../outside", out _, out _));
        Assert.False(RunConfigurationPaths.TryResolveWorkingDirectory(mainDir.Path, "~/secret", out _, out _));
        Assert.True(RunConfigurationPaths.TryResolveWorkingDirectory(mainDir.Path, "sub/../nested", out var resolved, out _));
        Assert.Equal(Path.GetFullPath(Path.Combine(mainDir.Path, "nested")), resolved);
    }

    [AvaloniaFact]
    public async Task RunConfigsViewModel_supports_add_edit_launch_and_delete_with_worktree_indicator()
    {
        var window = OpenWindow();
        try
        {
            using var mainDir = new TempDirectory();
            using var worktreeDir = new TempDirectory();
            var wtSubDir = Directory.CreateDirectory(Path.Combine(worktreeDir.Path, "packages", "core")).FullName;

            var projects = AppHost.Get<IProjectService>();
            var secrets = AppHost.Get<ISecretStore>();
            var fakeTerminals = AppHost.Get<FakeTerminalConnectionFactory>();
            var vm = AppHost.Get<RunConfigsViewModel>();

            var project = projects.AddProject(mainDir.Path, "UiProject");
            var worktree = projects.AddWorkspace(project, new ProjectWorkspace
            {
                Name = "feat/ui-run",
                Branch = "feat/ui-run",
                Path = worktreeDir.Path,
            });
            AppHost.Get<IItemOpener>().OpenTerminal(worktree.Id);
            Dispatcher.UIThread.RunJobs();

            vm.Refresh();
            Assert.True(vm.IsActiveWorktree);
            Assert.Contains("feat/ui-run", vm.TargetWorkspaceTitle);
            Assert.True(vm.IsEmpty);

            // Add via VM editor
            vm.StartAddCommand.Execute(null);
            Assert.True(vm.IsEditing);
            vm.EditName = "Dev server";
            vm.EditCommand = "npm run dev";
            vm.EditWorkingDirectory = "packages/core";
            Assert.False(vm.HasWorkingDirectoryError);
            Assert.Contains("packages", vm.EffectiveCwdPreview);
            vm.AddEnvRowCommand.Execute(null);
            vm.EnvRows[0].Key = "PORT";
            vm.EnvRows[0].Value = "3000";
            vm.AddSecretEnvRowCommand.Execute(null);
            vm.EnvRows[1].Key = "JWT_SECRET";
            vm.EnvRows[1].Value = "top-secret-jwt";

            await vm.SaveEditCommand.ExecuteAsync(null);
            Assert.False(vm.IsEditing);
            var row = Assert.Single(vm.Items);
            Assert.Equal("Dev server", row.Name);
            Assert.Equal("npm run dev", row.Command);
            Assert.Equal(Path.GetFullPath(wtSubDir), row.EffectiveCwdFull);

            // Edit without retyping secret preserves the stored secret
            row.EditCommand.Execute(null);
            Assert.True(vm.IsEditing);
            Assert.Equal(2, vm.EnvRows.Count);
            Assert.True(vm.EnvRows[1].IsSecret);
            Assert.True(vm.EnvRows[1].HasStoredSecret);
            Assert.Equal("", vm.EnvRows[1].Value);
            vm.EditCommand = "npm run dev -- --port 3001";
            await vm.SaveEditCommand.ExecuteAsync(null);
            Assert.Equal("npm run dev -- --port 3001", vm.Items[0].Command);

            // One-click launch
            var closed = false;
            vm.CloseRequested += (_, _) => closed = true;
            await vm.Items[0].LaunchCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(closed);

            var launchedSpec = fakeTerminals.Started[^1];
            Assert.Equal(Path.GetFullPath(wtSubDir), launchedSpec.WorkingDirectory);
            Assert.Contains("npm run dev -- --port 3001", string.Join(' ', launchedSpec.Arguments));
            Assert.Equal("3000", launchedSpec.Environment["PORT"]);
            Assert.Equal("top-secret-jwt", launchedSpec.Environment["JWT_SECRET"]);

            // Shell window hosts the RunConfigsToolbarButton and RunConfigsPopover
            Assert.NotNull(window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "RunConfigsToolbarButton"));

            // Delete removes config and deletes secret from ISecretStore
            var configId = vm.Items[0].Id;
            await vm.Items[0].DeleteCommand.ExecuteAsync(null);
            Assert.Empty(vm.Items);
            Assert.Empty(project.RunConfigurations);
            var remainingSecret = await secrets.GetAsync(
                RunConfigSecrets.SecretServiceName,
                RunConfigSecrets.SecretName(project.Id, configId, "JWT_SECRET"),
                TestContext.Current.CancellationToken);
            Assert.Null(remainingSecret);
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("octopus-rc-dir-").FullName;
        public void Dispose()
        {
            try { Directory.Delete(Path, true); } catch (IOException) { }
        }
    }
}
