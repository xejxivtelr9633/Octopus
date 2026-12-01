using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Octopus.App.Composition;
using Octopus.App.Plugins.Settings;
using Octopus.App.Settings;
using Octopus.App.Settings.Budget;
using Octopus.App.Settings.Mcp;
using Octopus.App.Settings.Sandboxes;
using Octopus.App.Settings.Shortcuts;
using Octopus.App.Settings.Terminal;
using TKCode.Arc;
using TKCode.Arc.Localization;
using Xunit;
using ArcSidebar = TKCode.Arc.Sidebar;

namespace Octopus.App.Tests.Settings;

public class SettingsSearchTests
{
    public SettingsSearchTests() => SettingsTestSupport.Reset();

    private static (Window Window, SettingsView View, ArcSidebar Nav, SearchField SearchBox, ScrollArea ResultsScroll, SettingsViewModel Model) Open(string? section = null)
    {
        var view = new SettingsView { InitialSection = section };
        var window = new Window { Width = 1280, Height = 800, Content = view };
        window.Show();
        Frames.Pump();

        var nav = view.GetVisualDescendants().OfType<ArcSidebar>().Single();
        var searchBox = view.FindControl<SearchField>("SearchBox")!;
        var resultsScroll = view.FindControl<ScrollArea>("SearchResultsScroll")!;
        return (window, view, nav, searchBox, resultsScroll, (SettingsViewModel)view.DataContext!);
    }

    [Fact]
    public void Catalog_covers_every_settings_section_and_has_valid_section_keys()
    {
        using var model = new SettingsViewModel(AppHost.Services);
        var sectionKeys = model.All.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        var indexedKeys = SettingsSearchCatalog.Entries.Select(e => e.SectionKey).ToHashSet(StringComparer.Ordinal);

        Assert.Subset(sectionKeys, indexedKeys);
        Assert.Equal(sectionKeys.Count, indexedKeys.Count);
        Assert.All(sectionKeys, key =>
            Assert.Contains(SettingsSearchCatalog.Entries, e => e.SectionKey == key && e.IsSectionOverview));
    }

    [Theory]
    [InlineData("terminal", "terminal")]
    [InlineData("scrollback", "terminal")]
    [InlineData("budget", "budget")]
    [InlineData("预算", "budget")]
    [InlineData("shortcuts", "shortcuts")]
    [InlineData("快捷键", "shortcuts")]
    [InlineData("sandboxes", "sandboxes")]
    [InlineData("沙盒", "sandboxes")]
    [InlineData("docker", "sandboxes")]
    [InlineData("MCP", "mcp")]
    [InlineData("plugins", "plugins")]
    [InlineData("插件", "plugins")]
    [InlineData("proxy", "agents")]
    [InlineData("代理", "agents")]
    public void Search_matches_cross_section_bilingual_keywords(string query, string expectedSectionKey)
    {
        using var model = new SettingsViewModel(AppHost.Services);
        model.SearchQuery = query;

        Assert.True(model.IsSearching);
        Assert.True(model.HasSearchResults);
        Assert.Contains(model.SearchResults, r => r.SectionKey == expectedSectionKey);
    }

    [Fact]
    public void Search_is_bilingual_regardless_of_active_ui_language()
    {
        var previous = ArcLanguage.Current;
        try
        {
            using var model = new SettingsViewModel(AppHost.Services);

            ArcLanguage.Set(LanguageTags.ZhCN);
            model.SearchQuery = "scrollback";
            Assert.Contains(model.SearchResults, r => r.SectionKey == "terminal");

            ArcLanguage.Set(LanguageTags.EnUS);
            model.SearchQuery = "熔断";
            Assert.Contains(model.SearchResults, r => r.SectionKey == "budget");
        }
        finally
        {
            ArcLanguage.Set(previous);
        }
    }

    [Fact]
    public void Multi_token_query_narrows_results_to_matching_option()
    {
        using var model = new SettingsViewModel(AppHost.Services);
        model.SearchQuery = "terminal font";

        Assert.NotEmpty(model.SearchResults);
        Assert.Equal("terminal", model.SearchResults[0].SectionKey);
        Assert.Equal("terminal.font", model.SearchResults[0].Id);
    }

    [AvaloniaFact]
    public void Searching_shows_cross_section_results_and_clearing_restores_navigation()
    {
        var (window, view, nav, searchBox, resultsScroll, model) = Open("agents");
        try
        {
            Assert.True(nav.IsVisible);
            Assert.False(resultsScroll.IsVisible);

            searchBox.Text = "budget";
            Frames.Pump();

            Assert.True(model.IsSearching);
            Assert.False(nav.IsVisible);
            Assert.True(resultsScroll.IsVisible);
            Assert.Contains(model.SearchResults, r => r.SectionKey == "budget" && !string.IsNullOrEmpty(r.SectionTitle));

            var resultsList = view.FindControl<ItemsControl>("SearchResultsList")!;
            var visibleTexts = resultsList.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(t.Text))
                .Select(t => t.Text!)
                .ToList();
            Assert.NotEmpty(visibleTexts);

            // Clearing the search box restores normal section navigation seamlessly.
            searchBox.Text = "";
            Frames.Pump();

            Assert.False(model.IsSearching);
            Assert.Empty(model.SearchResults);
            Assert.True(nav.IsVisible);
            Assert.False(resultsScroll.IsVisible);
            Assert.Equal("agents", nav.SelectedKey);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Clicking_search_result_navigates_directly_to_target_section()
    {
        var (window, view, nav, searchBox, _, model) = Open("agents");
        try
        {
            // Navigate to Budget by clicking its search result button in the sidebar.
            searchBox.Text = "budget";
            Frames.Pump();

            var resultsList = view.FindControl<ItemsControl>("SearchResultsList")!;
            var budgetResult = model.SearchResults.First(r => r.SectionKey == "budget");
            var targetButton = resultsList.GetVisualDescendants()
                .OfType<Avalonia.Controls.Button>()
                .First(b => ReferenceEquals(b.DataContext, budgetResult));

            var center = targetButton.TranslatePoint(new Point(targetButton.Bounds.Width / 2, targetButton.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Frames.Pump();

            Assert.Equal("budget", model.Selected.Key);
            Assert.IsType<BudgetSettingsViewModel>(model.Page);
            Assert.Equal("budget", nav.SelectedKey);

            // Navigate to Sandboxes, MCP, Shortcuts, Terminal, and Plugins via search activation.
            void ActivateFirst(string query, string expectedKey, Type expectedPageType)
            {
                searchBox.Text = query;
                Frames.Pump();
                var match = model.SearchResults.First(r => r.SectionKey == expectedKey);
                model.ActivateSearchResult(match);
                Frames.Pump();
                Assert.Equal(expectedKey, model.Selected.Key);
                Assert.IsType(expectedPageType, model.Page);
            }

            ActivateFirst("sandboxes", "sandboxes", typeof(SandboxesSettingsViewModel));
            ActivateFirst("MCP", "mcp", typeof(McpSettingsViewModel));
            ActivateFirst("shortcuts", "shortcuts", typeof(ShortcutsViewModel));
            ActivateFirst("scrollback", "terminal", typeof(TerminalSettingsViewModel));
            ActivateFirst("plugins", "plugins", typeof(PluginsSettingsViewModel));

            // Clearing search preserves the navigated section in normal navigation.
            model.ClearSearch();
            Frames.Pump();
            Assert.True(nav.IsVisible);
            Assert.Equal("plugins", nav.SelectedKey);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Unmatched_query_shows_empty_state_and_escape_clears_before_closing()
    {
        var (window, _, nav, searchBox, resultsScroll, model) = Open("general");
        var closed = false;
        ((SettingsView)window.Content!).CloseRequested += (_, _) => closed = true;

        try
        {
            searchBox.Text = "xyznonexistentkeyword999";
            Frames.Pump();

            Assert.True(model.IsSearching);
            Assert.True(model.ShowNoSearchResults);
            Assert.True(resultsScroll.IsVisible);
            Assert.False(nav.IsVisible);

            // First Escape clears active search instead of closing SettingsView.
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Frames.Pump();

            Assert.False(closed);
            Assert.False(model.IsSearching);
            Assert.True(nav.IsVisible);
            Assert.Equal("general", nav.SelectedKey);

            // Second Escape closes SettingsView when search is already empty.
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Frames.Pump();

            Assert.True(closed);
        }
        finally
        {
            window.Close();
        }
    }
}
