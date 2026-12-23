using System.Runtime.CompilerServices;
using AwAUI;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Files;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.FileSystem;
using Xunit;

namespace Octopus.App.Tests.Explorer;

public sealed class ExplorerSearchTests
{
    [Fact]
    public void Name_input_in_shell_finds_a_file_below_unloaded_directories()
    {
        using var app = new SearchWindow();
        var parent = Directory.CreateDirectory(Path.Combine(app.Root, "src", "nested", "deep", "more"));
        var path = Path.Combine(parent.FullName, "UnloadedTarget.cs");
        File.WriteAllText(path, "content");
        var ignored = Directory.CreateDirectory(Path.Combine(app.Root, "node_modules"));
        File.WriteAllText(Path.Combine(ignored.FullName, "UnloadedTarget.cs"), "ignored");

        AwAppHost.Get<IProjectService>().AddProject(app.Root);
        var runtime = app.Runtime;
        runtime.PlatformServices.Dispatcher.Attach(app.Session.Platform.Dispatcher);
        var state = runtime.ExplorerState;
        state.RootFiles.Add(new AwFileTreeNode(Path.Combine(app.Root, "src"), "src", "src", true) { HasUnloadedChildren = true });
        if (!runtime.LayoutState.ShowSecondarySidebar) runtime.LayoutState.ToggleSecondarySidebar();
        var shell = new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService };
        using var view = app.Session.MountNode(shell, new Size(1280, 800));
        SearchWindow.Click(view, "arc-search-field");
        view.Window.TypeText("unloadedtarget");
        app.Session.PumpFrames(2);

        Assert.Equal("unloadedtarget", state.FileFilterText);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            app.Session.PumpFrames(1);
            return state.NameSearchResults.Count > 0;
        }, TimeSpan.FromSeconds(5)));
        app.Session.PumpFrames(2);
        Assert.Equal(path, Assert.Single(state.NameSearchResults).FullPath);
        var row = SearchWindow.Find(view.Root.RootElement, "file-tree-row");
        Assert.Equal("src/nested/deep/more/UnloadedTarget.cs", row?.GetAttribute("data-path"));
        Assert.Empty(state.SearchResults);

        SearchWindow.Click(view, "file-tree-row");
        app.Session.PumpFrames(2);
        var file = Assert.IsType<AwFileTabView>(runtime.ActiveProjectDock?.ActivePane?.Content);
        Assert.Equal(path, file.State.Location.FilePath);
    }

    [Fact]
    public void Shell_switches_search_modes_and_reapplies_hidden_file_visibility_to_active_results()
    {
        using var app = new SearchWindow();
        var hidden = Directory.CreateDirectory(Path.Combine(app.Root, ".cache"));
        File.WriteAllText(Path.Combine(hidden.FullName, "Target.cs"), "hidden");
        File.WriteAllText(Path.Combine(app.Root, "Target.cs"), "SearchableText");
        AwAppHost.Get<IProjectService>().AddProject(app.Root);
        var runtime = app.Runtime;
        runtime.PlatformServices.Dispatcher.Attach(app.Session.Platform.Dispatcher);
        var state = runtime.ExplorerState;
        if (!runtime.LayoutState.ShowSecondarySidebar) runtime.LayoutState.ToggleSecondarySidebar();
        var shell = new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService };
        using var view = app.Session.MountNode(shell, new Size(1280, 800));

        SearchWindow.Click(view, "arc-search-field");
        view.Window.TypeText("tar");
        view.Window.TypeText("get");
        WaitForRows("file-tree-row", 2);
        state.ShowHiddenFiles = false;
        WaitForRows("file-tree-row", 1);
        Assert.Equal("Target.cs", Assert.Single(state.NameSearchResults).RelativePath);

        SearchWindow.Click(view, "explorer-search-mode-content");
        app.Session.PumpFrames(2);
        SearchWindow.Click(view, "arc-search-field");
        view.Window.TypeText("SearchableText");
        WaitForRows("search-match-row", 1);
        Assert.Equal("Target.cs", Assert.Single(state.SearchResults).RelativePath);
        SearchWindow.Click(view, "explorer-search-mode-name");
        WaitForRows("file-tree-row", 1);
        Assert.Equal("target", state.FileFilterText);

        void WaitForRows(string slot, int expected) =>
            Assert.True(SpinWait.SpinUntil(() =>
            {
                app.Session.PumpFrames(1);
                return SearchWindow.CountRows(view.Root.RootElement, slot) == expected;
            }, TimeSpan.FromSeconds(5)), slot);
    }

    [Fact]
    public async Task Late_results_cannot_replace_a_newer_query_or_repopulate_a_cleared_filter()
    {
        var token = TestContext.Current.CancellationToken;
        var search = new DelayedSearch();
        using var app = new SearchWindow(search);
        var runtime = app.Runtime;
        var stale = runtime.SearchFilesByNameAsync("slow", token);
        await runtime.SearchFilesByNameAsync("new", token);
        Assert.True(search.SlowToken.IsCancellationRequested);
        search.Release.SetResult();
        await stale;
        Assert.Equal("new", Assert.Single(runtime.ExplorerState.NameSearchResults).Name);

        await runtime.SearchFilesByNameAsync("  ", token);
        Assert.Empty(runtime.ExplorerState.NameSearchResults);
    }

    [Fact]
    public async Task Clearing_the_field_while_a_query_is_pending_discards_its_late_results()
    {
        var token = TestContext.Current.CancellationToken;
        var search = new DelayedSearch();
        using var app = new SearchWindow(search);
        var stale = app.Runtime.SearchFilesByNameAsync("slow", token);
        await app.Runtime.SearchFilesByNameAsync(string.Empty, token);
        search.Release.SetResult();
        await stale;
        Assert.True(search.SlowToken.IsCancellationRequested);
        Assert.Empty(app.Runtime.ExplorerState.NameSearchResults);
    }

    [Fact]
    public async Task Activating_another_projects_session_switches_the_search_root()
    {
        var token = TestContext.Current.CancellationToken;
        using var app = new SearchWindow();
        var runtime = app.Runtime;
        await runtime.InitializeAsync(token);
        var path = Path.Combine(app.Root, "First.cs");
        await File.WriteAllTextAsync(path, "content", token);
        var project = await runtime.AddProjectAsync(app.Root, cancellationToken: token);
        runtime.SidebarState.RequestNewSession();
        var session = Assert.Single(runtime.SidebarState.GetAllSessions(project.Id));
        var other = Directory.CreateDirectory(Path.Combine(app.Root, "other")).FullName;
        await runtime.AddProjectAsync(other, cancellationToken: token);
        var state = runtime.ExplorerState;
        await File.WriteAllTextAsync(Path.Combine(other, "Second.cs"), "previous", token);
        await runtime.SearchInProjectAsync("previous", token);
        Assert.Single(state.SearchResults);
        state.FileFilterText = "previous";
        runtime.SidebarState.ActivateSession(session);

        Assert.Equal(project.Id, runtime.SidebarState.CurrentProject?.Id);
        Assert.Equal(app.Root, state.ProjectPath);
        Assert.Empty(state.FileFilterText);
        Assert.Empty(state.SearchQuery);
        Assert.Empty(state.SearchResults);
        Assert.True(SpinWait.SpinUntil(() => !state.IsLoadingFiles, TimeSpan.FromSeconds(5)));
        await runtime.SearchFilesByNameAsync("first", token);
        Assert.Equal(path, Assert.Single(state.NameSearchResults).FullPath);
    }

    [Fact]
    public async Task Switching_workspaces_drops_the_filter_and_cancels_in_flight_results()
    {
        var token = TestContext.Current.CancellationToken;
        var search = new DelayedSearch();
        using var app = new SearchWindow(search);
        var state = app.Runtime.ExplorerState;
        state.FileFilterText = "slow";
        var stale = app.Runtime.SearchFilesByNameAsync("slow", token);
        state.ProjectPath = Directory.CreateDirectory(Path.Combine(app.Root, "other")).FullName;
        search.Release.SetResult();
        await stale;
        Assert.True(search.SlowToken.IsCancellationRequested);
        Assert.Empty(state.NameSearchResults);
        Assert.Empty(state.FileFilterText);
    }

    [Fact]
    public async Task Refreshing_the_same_workspace_updates_the_active_name_search_after_a_rename()
    {
        var token = TestContext.Current.CancellationToken;
        using var app = new SearchWindow();
        var runtime = app.Runtime;
        var state = runtime.ExplorerState;
        var path = Path.Combine(app.Root, "Target.cs");
        await File.WriteAllTextAsync(path, "content", token);
        state.FileFilterText = "target";
        await runtime.SearchFilesByNameAsync(state.FileFilterText, token);
        Assert.Equal("Target.cs", Assert.Single(state.NameSearchResults).Name);

        var renamed = Path.Combine(app.Root, "NewTarget.cs");
        File.Move(path, renamed);
        await runtime.RefreshExplorerAsync(app.Root, token);

        Assert.Equal("target", state.FileFilterText);
        Assert.True(SpinWait.SpinUntil(() => state.NameSearchResults is [{ Name: "NewTarget.cs" }], TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Remote_name_filter_uses_only_the_loaded_tree_even_when_the_path_exists_locally()
    {
        using var app = new SearchWindow();
        var state = app.Runtime.ExplorerState;
        state.IsRemoteWorkspace = true;
        state.RootFiles.Add(new AwFileTreeNode("/remote/Target.cs", "Target.cs", "Target.cs", false));
        var panel = new AwExplorerPanelView { State = state, OnSearchSubmitted = _ => Assert.Fail("Local search on remote workspace") };
        using var view = app.Session.MountNode(panel);
        SearchWindow.Click(view, "arc-search-field");
        view.Window.TypeText("target");
        app.Session.PumpFrames(2);
        Assert.Equal("target", state.FileFilterText);
        Assert.Equal("Target.cs", SearchWindow.Find(view.Root.RootElement, "file-tree-row")?.GetAttribute("data-path"));
    }

    private sealed class DelayedSearch : IFileSearchService
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken SlowToken { get; private set; }

        public async IAsyncEnumerable<FileEntry> SearchNamesAsync(
            string root, string query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (query == "slow")
            {
                SlowToken = cancellationToken;
                // A result already being produced may arrive even after the caller cancels.
                await Release.Task;
            }

            yield return new FileEntry(query, Path.Combine(root, query), false, false);
        }

        public IAsyncEnumerable<ContentMatch> SearchContentAsync(
            string root, string query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
