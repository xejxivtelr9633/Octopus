using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Files;
using Octopus.App.Files.Live;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Live;
using Octopus.App.RunConfigs;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CloudStateIsolationFilesPluginsTests
{
    [Fact]
    public void AwRunConfigsState_reset_and_can_manage_false_clear_state_and_hide_form_in_view()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwRunConfigsState("/workspace/local-project");
        state.Workspaces.Add(new AwRunConfigWorkspaceScope("ws-main", "main", "/workspace/local-project"));
        state.SelectWorkspace("ws-main");
        state.Configurations.Add(new ProjectRunConfiguration
        {
            Id = "dev",
            Name = "Dev Server",
            Command = "dotnet run",
        });
        state.ShowUntrustedTeamNotice = true;
        state.UntrustedTeamRunConfigCount = 2;
        state.UntrustedTeamNoticeText = "Untrusted team config";

        Assert.True(state.Start("dev"));
        Assert.Equal(1, state.RunningCount);

        state.StartAdd();
        state.EditName = "Build";
        state.EditCommand = string.Empty;
        state.AddEnvRow();
        Assert.False(state.SaveEdit());
        Assert.True(state.IsEditing);
        Assert.False(string.IsNullOrWhiteSpace(state.EditorError));

        var view = new AwRunConfigsView { State = state };
        using var handle = session.MountNode(view, new Size(420, 540));

        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "run-config-edit-form"));
        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "run-config-unsupported-hint"));

        // Switching to a Cloud/remote project sets CanManage = false: edit form & running state clear and view shows only the banner.
        state.CanManage = false;
        session.PumpFrames(2);

        Assert.False(state.IsEditing);
        Assert.Equal(0, state.RunningCount);
        Assert.Null(state.EditorError);
        Assert.Null(state.CwdError);
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "run-config-unsupported-hint"));
        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "run-config-edit-form"));
        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "run-config-card"));
        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "run-config-workspaces"));
        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "run-config-team-trust-banner"));

        // Reset clears all state cleanly.
        state.CanManage = true;
        state.StartAdd();
        state.AddEnvRow();
        state.Reset();

        Assert.False(state.IsEditing);
        Assert.Equal(0, state.RunningCount);
        Assert.Empty(state.Configurations);
        Assert.Empty(state.Workspaces);
        Assert.Empty(state.EditEnvRows);
        Assert.Null(state.EditorError);
        Assert.Null(state.CwdError);
        Assert.Equal(string.Empty, state.TargetWorkspacePath);
        Assert.Null(state.SelectedWorkspaceId);
        Assert.False(state.ShowUntrustedTeamNotice);
        Assert.Equal(0, state.UntrustedTeamRunConfigCount);
        Assert.Equal(string.Empty, state.UntrustedTeamNoticeText);
    }

    [Fact]
    public void AwFileLocation_remote_strips_project_root_using_posix_paths()
    {
        var nested = AwFileLocation.Remote(
            localCopyPath: "/tmp/cache/App.cs",
            remotePath: "/home/octo/workspace/app/src/App.cs",
            projectRoot: "/home/octo/workspace/app/");

        Assert.True(nested.IsRemote);
        Assert.Equal("src/App.cs", nested.RelativePath);
        Assert.Equal("src/", nested.Folder);
        Assert.Equal("App.cs", nested.Label);
        Assert.Equal("/home/octo/workspace/app/src/App.cs", nested.DisplayPath);

        var rootFile = AwFileLocation.Remote(
            localCopyPath: "/tmp/cache/README.md",
            remotePath: "/home/octo/workspace/app/README.md",
            projectRoot: "/home/octo/workspace/app");

        Assert.Equal("README.md", rootFile.RelativePath);
        Assert.Equal(string.Empty, rootFile.Folder);
        Assert.Equal("README.md", rootFile.Label);

        // Sibling directory sharing a string prefix must not be stripped.
        var sibling = AwFileLocation.Remote(
            localCopyPath: "/tmp/cache/Other.cs",
            remotePath: "/home/octo/workspace/app2/Other.cs",
            projectRoot: "/home/octo/workspace/app");

        Assert.Equal("/home/octo/workspace/app2/Other.cs", sibling.RelativePath);
        Assert.Equal("/home/octo/workspace/app2/", sibling.Folder);
        Assert.Equal("Other.cs", sibling.Label);
    }

    [Fact]
    public async Task Remote_file_and_diff_tabs_fail_save_cleanly_without_handler_and_never_write_local_disk()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-remote-save-test-").FullName;
        try
        {
            var nonExistentLocalPath = Path.Combine(tempDir, "should-not-be-created.cs");
            var location = AwFileLocation.Remote(nonExistentLocalPath, "/home/octo/workspace/app/Program.cs", "/home/octo/workspace/app");

            using var fileState = new AwFileTabState(location);
            fileState.LoadCleanText("var x = 1;\n");
            fileState.ApplyEditorText("var x = 2;\n");

            var savedFile = await fileState.SaveAsync(ct);
            Assert.False(savedFile);
            Assert.False(string.IsNullOrWhiteSpace(fileState.SaveError));
            Assert.True(fileState.HasUnsavedChanges);
            Assert.False(File.Exists(nonExistentLocalPath));

            using var editorDoc = fileState.GetOrCreateEditorDocument();
            Assert.NotNull(editorDoc);
            var remoteUri = AwFileTabState.BuildDefaultDocumentUri(location.DisplayPath, isRemote: true);
            Assert.Equal("file:///home/octo/workspace/app/Program.cs", remoteUri.AbsoluteUri);

            using var diffState = new AwDiffTabState(location, "var x = 1;\n", "var x = 1;\n")
            {
                IsReadOnly = false,
            };
            diffState.UpdateModifiedText("var x = 3;\n");

            var savedDiff = await diffState.SaveAsync(ct);
            Assert.False(savedDiff);
            Assert.False(string.IsNullOrWhiteSpace(diffState.SaveError));
            Assert.True(diffState.HasUnsavedChanges);
            Assert.False(File.Exists(nonExistentLocalPath));

            diffState.IsConflictMode = true;
            var savedResolved = await diffState.SaveAndMarkResolvedAsync(ct);
            Assert.False(savedResolved);
            Assert.False(string.IsNullOrWhiteSpace(diffState.SaveError));
            Assert.True(diffState.IsConflictMode);
            Assert.False(File.Exists(nonExistentLocalPath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AwRemoteFileWatchBridge_isolates_identical_paths_across_hosts()
    {
        var ct = TestContext.Current.CancellationToken;
        const string sharedRoot = "/home/octo/workspace/app";
        const string sharedFile = "/home/octo/workspace/app/Program.cs";

        using var tabHostA = new AwFileTabState(AwFileLocation.Remote("/tmp/cache-a/Program.cs", sharedFile, sharedRoot));
        using var tabHostB = new AwFileTabState(AwFileLocation.Remote("/tmp/cache-b/Program.cs", sharedFile, sharedRoot));
        tabHostA.LoadCleanText("host-a-v1");
        tabHostB.LoadCleanText("host-b-v1");

        var fetchesA = 0;
        var fetchesB = 0;
        tabHostA.RemoteRefreshHandler = _ =>
        {
            Interlocked.Increment(ref fetchesA);
            return Task.FromResult("host-a-v2");
        };
        tabHostB.RemoteRefreshHandler = _ =>
        {
            Interlocked.Increment(ref fetchesB);
            return Task.FromResult("host-b-v2");
        };

        using var watchBridge = new AwRemoteFileWatchBridge(debounceWindow: TimeSpan.FromSeconds(10));
        using var handleA = watchBridge.WatchFile(tabHostA, sharedFile, watchedRoot: sharedRoot, hostId: "host-a");
        using var handleB = watchBridge.WatchFile(tabHostB, sharedFile, watchedRoot: sharedRoot, hostId: "host-b");

        watchBridge.NotifyHostPathsChanged(sharedRoot, [sharedFile], hostId: "host-a");
        await watchBridge.FlushNowAsync(ct);

        Assert.Equal(1, Volatile.Read(ref fetchesA));
        Assert.Equal(0, Volatile.Read(ref fetchesB));
        Assert.Equal("host-a-v2", tabHostA.Text);
        Assert.Equal("host-b-v1", tabHostB.Text);
    }

    [Fact]
    public void AwBotDockController_preserves_remote_host_and_joins_home_files_with_posix_slashes()
    {
        var captured = new List<ProjectItem>();
        var registry = new AwTabContentRegistry((_, item) =>
        {
            captured.Add(item);
            return new AwTabContentHandle(item.Id, item.Kind, new Div { Children = [new Text(item.Title)] });
        });

        using var botDock = new AwBotDockController(
            botId: "bot-cloud",
            botName: "Cloud Bot",
            botHomePath: "/home/octo/.octopus/bots/bot-cloud/",
            registry: registry,
            remoteHost: "  cloud-host-1  ");

        Assert.Equal("cloud-host-1", botDock.BackingProject.RemoteHost);

        _ = botDock.OpenHomeFileTab("soul", "SOUL.md");
        var fileItem = Assert.Single(captured);
        Assert.Equal("/home/octo/.octopus/bots/bot-cloud/SOUL.md", fileItem.FilePath);
    }

    [Fact]
    public void AwEmptyProjectView_hides_open_file_tile_when_callback_is_null()
    {
        using var session = AwTestApp.Fresh();

        var cloudEmpty = new AwEmptyProjectView
        {
            OnNewTerminal = static () => { },
            OnNewAgent = static () => { },
            OnOpenFile = null,
        };
        using (var handle = session.MountNode(cloudEmpty, new Size(800, 600)))
        {
            Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-action", "empty-new-terminal"));
            Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-action", "empty-new-agent"));
            Assert.Null(FindByAttribute(handle.Root.RootElement, "data-action", "empty-open-file"));
        }

        var localEmpty = new AwEmptyProjectView
        {
            OnNewTerminal = static () => { },
            OnNewAgent = static () => { },
            OnOpenFile = static () => { },
        };
        using (var handle = session.MountNode(localEmpty, new Size(800, 600)))
        {
            Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-action", "empty-open-file"));
        }
    }

    [Fact]
    public void AwPluginTextEditorHost_preserves_remote_metadata_and_skips_local_path_normalization()
    {
        using var session = AwTestApp.Fresh();

        const string remotePath = "relative/remote/dir\\App.cs";
        var location = AwFileLocation.Remote("/tmp/cache/App.cs", remotePath, "/home/octo/workspace/app");
        using var fileState = new AwFileTabState(location);
        fileState.LoadCleanText("public sealed class App {}\n");

        CodeEditor? liveEditor = null;
        var fileView = new AwFileTabView
        {
            State = fileState,
            OnCodeEditorReady = editor => liveEditor = editor,
        };

        using var handle = session.MountNode(fileView, new Size(800, 480));
        Assert.NotNull(liveEditor);

        using var bridge = new AwPluginTextEditorBridge();
        var surfaces = new AwPluginSurfaceHub(static () => throw new InvalidOperationException("Unused in unit test."));
        var context = new AwPluginContextStore();
        using var editorHost = new AwPluginTextEditorHost(bridge, surfaces, context, static () => null);

        editorHost.RegisterEditor(
            editorId: "ed-remote-1",
            filePath: remotePath,
            editor: liveEditor!,
            languageId: "csharp",
            projectId: "proj-remote",
            isReadOnly: false,
            setActive: true,
            isRemote: true,
            remoteHostId: "cloud-host-1",
            remotePath: "/home/octo/workspace/app/src/App.cs");

        var snapshot = editorHost.TryReadBuffer("ed-remote-1");
        Assert.NotNull(snapshot);
        Assert.True(snapshot!.IsRemote);
        Assert.Equal("cloud-host-1", snapshot.RemoteHostId);
        Assert.Equal("/home/octo/workspace/app/src/App.cs", snapshot.RemotePath);
        Assert.Equal("relative/remote/dir/App.cs", snapshot.Path);
        Assert.DoesNotContain(Environment.CurrentDirectory.Replace('\\', '/'), snapshot.Path, StringComparison.Ordinal);
    }

    private static Element? FindByAttribute(Element root, string name, string expectedValue)
    {
        if (string.Equals(root.GetAttribute(name), expectedValue, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttribute(child, name, expectedValue) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
