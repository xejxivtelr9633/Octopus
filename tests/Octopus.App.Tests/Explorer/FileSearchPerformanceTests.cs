using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AwAUI;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Runtime;
using Octopus.FileSystem;
using Xunit;

namespace Octopus.App.Tests.Explorer;

// Opt-in large-checkout benchmarks. See tools/benchmark-search.md for the pinned corpus and sample format.
public sealed class FileSearchPerformanceTests
{
    [Fact]
    public Task Full_text_search_from_input_to_render() =>
        MeasureAsync(AwExplorerSearchMode.Content, "OCTOPUS_SEARCH_BENCHMARK");

    [Fact]
    public Task File_name_search_from_input_to_render() =>
        MeasureAsync(AwExplorerSearchMode.Name, "OCTOPUS_NAME_BENCHMARK");

    private static async Task MeasureAsync(AwExplorerSearchMode mode, string prefix)
    {
        var root = Environment.GetEnvironmentVariable(prefix + "_ROOT");
        var output = Environment.GetEnvironmentVariable(prefix + "_OUTPUT");
        var token = TestContext.Current.CancellationToken;
        using var app = new SearchWindow();
        var runtime = app.Runtime;
        runtime.PlatformServices.Dispatcher.Attach(app.Session.Platform.Dispatcher);
        var state = runtime.ExplorerState;
        if (!string.IsNullOrEmpty(root))
        {
            Assert.True(Directory.Exists(root), root);
            state.ProjectPath = Path.GetFullPath(root);
        }

        state.SearchMode = mode;
        var byName = mode == AwExplorerSearchMode.Name;
        var service = AwAppHost.Get<IFileSearchService>();
        var options = new ContentSearchOptions();
        Task? search = null;
        var submitted = 0L;
        var panel = new AwExplorerPanelView
        {
            State = state,
            OnSearchSubmitted = query =>
            {
                submitted = Stopwatch.GetTimestamp();
                Assert.Null(search);
                search = byName ? runtime.SearchFilesByNameAsync(query, token) : runtime.SearchInProjectAsync(query, token);
            },
        };
        using var view = app.Session.MountNode(panel, new Size(380, 580));
        if (string.IsNullOrEmpty(root))
        {
            // Exercise the same input and rendering path in CI without a large checkout.
            File.WriteAllText(Path.Combine(app.Root, "HttpClient.cs"), "TryStartNoGCRegion");
            var smoke = await QueryAsync("smoke", byName ? "HttpClient.cs" : "TryStartNoGCRegion");
            Assert.Equal(1, smoke.Matches);
            return;
        }

        Assert.False(string.IsNullOrWhiteSpace(output));
        var samples = new List<Sample>();
        if (byName)
        {
            samples.Add(await QueryAsync("cold", "HttpClient.cs"));
            string[] names =
            [
                "AssemblyLoad", "SocketAsyncEventArgs", "Directory.Build.props", "SafeHandle", "CancellationTokenSource.cs",
                "Thread.cs", "arraypool", "jitconfig", "HttpClient", "test", "jsonseri", "StringBuilder",
            ];
            foreach (var name in names) samples.Add(await QueryAsync("warm", name));
        }
        else
        {
            samples.Add(await QueryAsync("cold", "TryStartNoGCRegion"));
            // Keep the original indexing interval without resuming on another headless dispatcher thread.
            Thread.Sleep(TimeSpan.FromSeconds(10));
            string[] queries =
            [
                "GetRequiredCustomModifiers", "GCHeapHardLimit", "Vector128.Create", "NamespaceHandling",
                "SocketsHttpHandler", "CancellationTokenSource", "using System;", "GetHeapLimitForRuntime",
            ];
            foreach (var query in queries) await QueryAsync("warmup", query);
            for (var round = 0; round < 6; round++)
            {
                for (var i = 0; i < queries.Length; i++)
                {
                    samples.Add(await QueryAsync("warm", queries[(i + round) % queries.Length]));
                }
            }

            samples.Add(await QueryAsync("short", "jit"));
        }

        File.WriteAllText(output, JsonSerializer.Serialize(samples));

        async Task<Sample> QueryAsync(string phase, string query)
        {
            token.ThrowIfCancellationRequested();
            state.SearchQuery = string.Empty;
            state.FileFilterText = string.Empty;
            app.Session.PumpFrames(2);
            SearchWindow.Click(view, "arc-search-field");
            search = null;
            var indexed = !byName && service.HasIndexedContentSearch(state.ProjectPath, query, options);
            var started = Stopwatch.GetTimestamp();
            view.Window.TypeText(query);
            Assert.NotNull(search);
            // Pump the result frame on the window's owning thread. Await only after the real search has settled.
            Assert.True(SpinWait.SpinUntil(() =>
            {
                app.Session.PumpFrames(1);
                return search.IsCompleted;
            }, TimeSpan.FromSeconds(30)), query);
            await search;
            var completed = Stopwatch.GetTimestamp();
            var before = view.Root.FrameNumber;
            view.Host.RequestFrame();
            app.Session.PumpFrames(1);
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Assert.True(view.Root.FrameNumber > before);
            Assert.Equal(query, byName ? state.FileFilterText : state.SearchQuery);
            Assert.Null(state.SearchError);
            var names = state.NameSearchResults;
            var groups = state.SearchResults;
            var count = byName ? names.Count : groups.Sum(g => g.Matches.Count);
            var rendered = SearchWindow.CountRows(view.Root.RootElement, byName ? "file-tree-row" : "search-match-row");
            var headers = byName ? 0 : SearchWindow.CountRows(view.Root.RootElement, "search-file-group");
            Assert.Equal(count, rendered);
            Assert.Equal(byName ? 0 : groups.Count, headers);
            if (byName)
            {
                Assert.All(names, node => Assert.Contains(query, node.Name, StringComparison.OrdinalIgnoreCase));
            }

            var rows = byName
                ? JsonSerializer.SerializeToUtf8Bytes(names.Select(n => new { n.RelativePath, n.IsDirectory }))
                : JsonSerializer.SerializeToUtf8Bytes(groups.SelectMany(g => g.Matches.Select(m =>
                    new { m.RelativePath, m.LineNumber, m.Column, m.MatchLength, m.LineText })));
            return new Sample(phase, query, elapsed, count, byName ? names.Count : groups.Count,
                byName ? count == AwWorkbenchRuntime.MaxNameSearchResults : state.IsSearchTruncated,
                Convert.ToHexString(SHA256.HashData(rows)), rendered + headers,
                Stopwatch.GetElapsedTime(started, submitted).TotalMilliseconds, Stopwatch.GetElapsedTime(submitted, completed).TotalMilliseconds, indexed);
        }
    }

    private sealed record Sample(string Phase, string Query, double Milliseconds, int Matches, int Files, bool Truncated,
        string ResultSha256, int Rows, double InputDelayMs, double SearchMs, bool Indexed);
}
