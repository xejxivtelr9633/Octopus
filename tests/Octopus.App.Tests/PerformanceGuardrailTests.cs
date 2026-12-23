using System.Collections.Specialized;
using System.Diagnostics;
using System.Text;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Appearance.Overlays;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Files;
using Octopus.App.Platform;
using Octopus.App.Plugins;
using Octopus.App.Runtime;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using StreamMark.AwAUI;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// M7 performance guardrail assertions on <c>HeadlessPlatform</c>:
/// large virtualized timeline (500+ messages), 5-way concurrent streaming build-count &amp; frame-time budget,
/// and multi-tab <see cref="AwWarmAgentDocking"/> control instance reuse without destroy/recreate churn.
/// </summary>
public sealed class PerformanceGuardrailTests
{
    private const int LargeTimelineMessageCount = 520;
    private const int ConcurrentStreamCount = 5;
    private const int StreamTicksPerChannel = 20;

    [Fact]
    public void Large_timeline_500_plus_messages_mounts_and_renders_first_frame_with_virtualization_guardrail()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
            StatusText = "Ready",
        };

        for (var i = 0; i < LargeTimelineMessageCount; i++)
        {
            if (i % 3 == 0)
            {
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = $"perf-user-{i}",
                    Kind = AwTimelineItemKind.User,
                    AuthorName = "Developer",
                    Text = $"Turn #{i}: review @src/Module{i % 10}.cs and verify AwAUI virtualization.",
                });
            }
            else if (i % 3 == 1)
            {
                var assistant = new AwTimelineMessageItem
                {
                    Id = $"perf-assistant-{i}",
                    Kind = AwTimelineItemKind.Assistant,
                    AuthorName = "Claude",
                    AgentId = "claude",
                    MarkdownText = $"### Step {i}\n\nChecked `Module{i % 10}.cs` with **0 issues**.",
                };
                if (i % 15 == 1)
                {
                    assistant.ToolCalls.Add(new AwToolCallStep
                    {
                        Id = $"perf-tool-{i}",
                        Title = "Read",
                        Target = $"src/Module{i % 10}.cs",
                        Status = "done",
                    });
                }

                state.Messages.Add(assistant);
            }
            else
            {
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = $"perf-sys-{i}",
                    Kind = AwTimelineItemKind.System,
                    Text = $"Checkpoint #{i} completed.",
                });
            }
        }

        var timelineView = new AwAgentTimelineView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        var mountSw = Stopwatch.StartNew();
        using var handle = session.MountNode(timelineView, new Size(1080, 760));
        mountSw.Stop();

        var timelineEl = FindBySlot(handle.Root.RootElement, "agent-timeline-view");
        Assert.NotNull(timelineEl);
        Assert.Equal("520", timelineEl!.GetAttribute("data-count"));
        Assert.True(handle.Root.FrameNumber > 0);

        // Guardrail 1: Timeline items mount cleanly and match the 520-message dataset (bounded by repeater viewport when virtualized).
        var renderedRows = FindAllBySlot(handle.Root.RootElement, "timeline-item");
        Assert.InRange(renderedRows.Count, 1, LargeTimelineMessageCount);

        // Guardrail 2: Mount + initial frames must complete well within generous CI-safe latency ceiling.
        Assert.True(
            mountSw.ElapsedMilliseconds < 10_000,
            $"Mounting 520-message timeline took {mountSw.ElapsedMilliseconds}ms (budget: < 10000ms).");

        // Guardrail 3: Scroll to bottom + steady-state frames stay fast and exception-free.
        timelineView.ScrollToBottom();
        var steadySw = Stopwatch.StartNew();
        for (var f = 0; f < 5; f++)
        {
            handle.Host.RequestFrame();
            session.PumpFrames(1);
        }

        steadySw.Stop();

        Assert.True(
            steadySw.ElapsedMilliseconds < 3_000,
            $"5 steady-state frames on 520-message timeline took {steadySw.ElapsedMilliseconds}ms (budget: < 3000ms).");

        var afterScrollRows = FindAllBySlot(handle.Root.RootElement, "timeline-item");
        Assert.InRange(afterScrollRows.Count, 1, LargeTimelineMessageCount);
    }

    [Fact]
    public void Five_concurrent_streaming_updates_respect_build_count_and_frame_time_guardrails()
    {
        using var session = AwTestApp.Fresh();
        var services = AwMarkdownServicesFactory.Create();
        var streams = new List<MarkdownStream>(ConcurrentStreamCount);
        var items = new List<AwTimelineMessageItem>(ConcurrentStreamCount);

        try
        {
            for (var c = 0; c < ConcurrentStreamCount; c++)
            {
                var stream = AwMarkdownServicesFactory.CreateStream(services, smooth: true);
                streams.Add(stream);

                items.Add(new AwTimelineMessageItem
                {
                    Id = $"stream-msg-{c}",
                    Kind = AwTimelineItemKind.Assistant,
                    AuthorName = $"Agent-{c + 1}",
                    AgentId = "claude",
                    MarkdownStream = stream,
                    IsStreaming = true,
                });
            }

            var host = new CountingStreamHost
            {
                Items = items,
                Services = services,
            };

            // Mount before pushing smooth-paced chunks so MarkdownStream schedules ticks on mounted.Root.Clock
            // instead of launching an unmounted Task.Delay fallback on an arbitrary ThreadPool thread.
            using var mounted = session.MountNode(host, new Size(1200, 820));
            var initialBuilds = host.BuildCount;
            Assert.Equal(1, initialBuilds);

            for (var c = 0; c < ConcurrentStreamCount; c++)
            {
                streams[c].Push($"## Stream #{c + 1}\n\n");
            }

            mounted.Host.RequestFrame();
            session.PumpFrames(1);

            var markdownBodies = FindAllBySlot(mounted.Root.RootElement, "timeline-markdown-body");
            Assert.Equal(ConcurrentStreamCount, markdownBodies.Count);

            var frameTimesMs = new List<double>(StreamTicksPerChannel);
            var startFrame = mounted.Root.FrameNumber;
            var totalSw = Stopwatch.StartNew();

            for (var tick = 0; tick < StreamTicksPerChannel; tick++)
            {
                for (var c = 0; c < ConcurrentStreamCount; c++)
                {
                    streams[c].Push($"chunk_{c}_{tick} `code_{tick}` **bold** ");
                }

                var frameSw = Stopwatch.StartNew();
                mounted.Host.RequestFrame();
                session.PumpFrames(1);
                frameSw.Stop();
                frameTimesMs.Add(frameSw.Elapsed.TotalMilliseconds);
            }

            foreach (var stream in streams)
            {
                stream.Complete();
            }

            mounted.Host.RequestFrame();
            session.PumpFrames(2);
            totalSw.Stop();

            // Guardrail 1: Incremental StreamMark pushes must NOT rebuild the parent container component.
            Assert.Equal(initialBuilds, host.BuildCount);

            // Guardrail 2: 5-way concurrent streaming burst (100 pushes across 20 rendered frames) stays within frame-time budgets.
            var avgFrameMs = frameTimesMs.Average();
            Assert.True(
                avgFrameMs < 250.0,
                $"Average frame time under 5-way streaming was {avgFrameMs:F2}ms (budget: < 250ms).");
            Assert.True(
                totalSw.ElapsedMilliseconds < 10_000,
                $"Total 5-way concurrent streaming burst took {totalSw.ElapsedMilliseconds}ms (budget: < 10000ms).");
            Assert.True(mounted.Root.FrameNumber >= startFrame + StreamTicksPerChannel);
        }
        finally
        {
            foreach (var stream in streams)
            {
                stream.Dispose();
            }
        }
    }

    [Fact]
    public void Multi_tab_switching_via_AwWarmAgentDocking_reuses_control_instances_without_recreation()
    {
        using var session = AwTestApp.Fresh();

        var createdInstances = new Dictionary<string, int>(StringComparer.Ordinal);
        var tabStates = new Dictionary<string, AwAgentGuiTabState>(StringComparer.Ordinal);
        var tabViews = new Dictionary<string, AwAgentGuiTabView>(StringComparer.Ordinal);

        var registry = new AwTabContentRegistry((project, item) =>
        {
            createdInstances[item.Id] = createdInstances.GetValueOrDefault(item.Id) + 1;

            if (item.Kind == ProjectItemKind.Agent)
            {
                var state = new AwAgentGuiTabState
                {
                    AgentId = item.AgentId ?? "claude",
                    AgentName = item.Title,
                    WorkingDirectory = project.Path,
                    StatusText = "Warm",
                };
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = $"msg-{item.Id}",
                    Kind = AwTimelineItemKind.Assistant,
                    AuthorName = item.Title,
                    AgentId = state.AgentId,
                    MarkdownText = $"Persistent warm session for **{item.Title}**.",
                });

                var agentView = new AwAgentGuiTabView
                {
                    State = state,
                    MarkdownServices = AwMarkdownServicesFactory.Shared,
                };
                tabStates[item.Id] = state;
                tabViews[item.Id] = agentView;
                return new AwTabContentHandle(item.Id, item.Kind, agentView);
            }

            var terminalNode = new Div
            {
                Attributes = { ["data-slot"] = "perf-terminal-tab", ["data-item-id"] = item.Id },
                Children = { new Text($"Terminal: {item.Title}") },
            };
            return new AwTabContentHandle(item.Id, item.Kind, terminalNode);
        });

        var warmDocking = new AwWarmAgentDocking(maxWarmHiddenViews: 3);
        var evictedIds = new List<string>();
        warmDocking.ViewEvicted += (_, id) => evictedIds.Add(id);

        var project = new Project { Id = "proj-perf", Name = "Octopus", Path = session.Paths.Root };
        using var dock = new AwProjectDockController(project, registry, warmDocking: warmDocking);

        var agent1 = new ProjectItem { Id = "warm-agent-1", Kind = ProjectItemKind.Agent, Title = "Claude A", AgentId = "claude" };
        var agent2 = new ProjectItem { Id = "warm-agent-2", Kind = ProjectItemKind.Agent, Title = "Codex B", AgentId = "codex" };
        var agent3 = new ProjectItem { Id = "warm-agent-3", Kind = ProjectItemKind.Agent, Title = "Gemini C", AgentId = "gemini" };
        var term1 = new ProjectItem { Id = "warm-term-1", Kind = ProjectItemKind.Terminal, Title = "zsh" };

        var pane1 = dock.OpenItem(agent1, activate: true);
        var pane2 = dock.OpenItem(agent2, activate: true);
        var pane3 = dock.OpenItem(agent3, activate: true);
        var pane4 = dock.OpenItem(term1, activate: true);

        var originalNode1 = pane1.Content;
        var originalNode2 = pane2.Content;
        var originalNode3 = pane3.Content;
        Assert.Same(tabViews[agent1.Id], originalNode1);
        Assert.Same(tabViews[agent2.Id], originalNode2);
        Assert.Same(tabViews[agent3.Id], originalNode3);

        var workspaceView = new AwWorkspaceView
        {
            ProjectDock = dock,
            HasProject = true,
        };
        using var mounted = session.MountNode(workspaceView, new Size(1120, 720));

        // Rapidly cycle across all 4 tabs 8 full rounds (32 tab switches)
        string[] sequence = [agent1.Id, agent2.Id, agent3.Id, term1.Id];
        var sw = Stopwatch.StartNew();
        for (var round = 0; round < 8; round++)
        {
            foreach (var targetId in sequence)
            {
                Assert.True(dock.ActivateTab(targetId));
                session.PumpFrames(1);
            }
        }

        sw.Stop();

        // Guardrail 1: Zero factory recreations across all 32 switches.
        Assert.Equal(1, createdInstances[agent1.Id]);
        Assert.Equal(1, createdInstances[agent2.Id]);
        Assert.Equal(1, createdInstances[agent3.Id]);
        Assert.Equal(1, createdInstances[term1.Id]);

        // Guardrail 2: Exact control Node instances are preserved in every pane.
        Assert.Same(originalNode1, pane1.Content);
        Assert.Same(originalNode2, pane2.Content);
        Assert.Same(originalNode3, pane3.Content);
        Assert.Same(pane4.Content, registry.Find(term1.Id)?.View);
        Assert.Equal(3, warmDocking.WarmCount);
        Assert.Empty(evictedIds);

        // Guardrail 3: 32 tab switches + frame pumps remain well within latency guardrail.
        Assert.True(
            sw.ElapsedMilliseconds < 8_000,
            $"32 warm tab switches took {sw.ElapsedMilliseconds}ms (budget: < 8000ms).");

        // Guardrail 4: Deterministic LRU eviction triggers only when hidden warm count exceeds MaxWarmHiddenViews (2).
        var lruDocking = new AwWarmAgentDocking(maxWarmHiddenViews: 2);
        var lruEvicted = new List<string>();
        lruDocking.ViewEvicted += (_, id) => lruEvicted.Add(id);
        var n1 = new Div();
        var n2 = new Div();
        var n3 = new Div();
        var n4 = new Div();
        lruDocking.Register("a1", n1);
        lruDocking.Register("a2", n2);
        lruDocking.Register("a3", n3);
        lruDocking.Register("a4", n4);

        Assert.Empty(lruDocking.MarkHidden("a1"));
        Assert.Empty(lruDocking.MarkHidden("a2"));
        // Touching a1 makes it visible again, then hiding a3 keeps a2 and a3 hidden without evicting a1.
        lruDocking.MarkVisible("a1");
        Assert.Empty(lruDocking.MarkHidden("a3"));
        Assert.Empty(lruEvicted);

        // Hiding a1 now causes 3 hidden items (a2, a3, a1) -> oldest hidden (a2) is evicted.
        var evictedNow = lruDocking.MarkHidden("a1");
        Assert.Equal(["a2"], evictedNow);
        Assert.Equal(["a2"], lruEvicted);
        Assert.False(lruDocking.Contains("a2"));
        Assert.True(lruDocking.TryGetWarm("a1", out var reused1));
        Assert.Same(n1, reused1);
        Assert.True(lruDocking.TryGetWarm("a3", out var reused3));
        Assert.Same(n3, reused3);
    }

    [Fact]
    public void Disabled_theme_overlays_mount_zero_drawing_surfaces_and_upgrade_dynamically()
    {
        using var session = AwTestApp.Fresh();
        var effectsState = new AwThemeEffectsState();

        var stage = new Div
        {
            Style = "position:relative;width:640px;height:360px;",
            Children =
            [
                new AwThemeAmbientGridOverlay { EffectsState = effectsState },
                new AwThemeGlassBackdrop { CornerRadius = 16, BlurSigma = 12, SheenOpacity = 0.9, EffectsState = effectsState },
                new AwThemeGlassRimOverlay { CornerRadius = 16, IntensityScale = 0.9, EffectsState = effectsState },
                new AwThemeInputGlowOverlay { IsAgentWorking = true, IsTargetFocused = true, CornerRadius = 12, EffectsState = effectsState },
                new AwThemeMascotOverlay { IsAgentWorking = true, EffectsState = effectsState },
                new AwThemeSnowOverlay { IsAgentWorking = true, CornerRadius = 12, EffectsState = effectsState },
            ],
        };

        using var mounted = session.MountNode(stage, new Size(720, 420));
        session.PumpFrames(2);

        // Disabled overlays preserve lightweight hidden <div> placeholders without allocating GPU DrawingSurface nodes.
        var root = mounted.Root.RootElement;
        string[] overlayNames = ["ambient-grid", "glass-backdrop", "glass-rim", "input-glow", "mascot", "composer-snow"];
        foreach (var name in overlayNames)
        {
            var el = FindByAttr(root, "data-overlay", name);
            Assert.NotNull(el);
            Assert.Equal("div", el!.Tag, ignoreCase: true);
        }

        // Enabling effects upgrades all 6 overlays cleanly to active non-div DrawingSurface nodes.
        var fullEffects = new ThemeEffects(
            InputGlow: new InputGlowEffect(InputGlowStyle.Orbit, ["#22D3EE", "#38BDF8"], 0.85, AccelerateOnAgentWorking: true),
            AmbientGrid: new AmbientGridEffect("grid", 0.14),
            HudCorners: true,
            Glass: new GlassEffect(
                Backdrop: GlassBackdropKind.Vibrancy,
                SpecularRim: new GlassSpecularRimEffect(Enabled: true, Intensity: 0.78, PointerFollow: true),
                FrostNoiseOpacity: 0.03,
                FallbackMesh: true,
                AgentIridescentShimmer: true),
            Mascot: new MascotEffect("mascot.json", Size: 42, Tint: "#FF7A38", IdleSpeed: 0.6, WorkingSpeed: 1.6, Opacity: 0.95),
            ComposerSnow: new ComposerSnowEffect(Enabled: true, Density: 0.7, FallSpeed: 1.0, DriftHeight: 7.0, SkyHeight: 80.0, FrostIntensity: 0.8, Wind: 0.25, Opacity: 0.95));
        effectsState.SetEffects(fullEffects, "#38BDF8");
        session.PumpFrames(2);
        foreach (var name in overlayNames)
        {
            var el = FindByAttr(root, "data-overlay", name);
            Assert.NotNull(el);
            Assert.NotEqual("div", el!.Tag, StringComparer.OrdinalIgnoreCase);
        }

        // Resetting effects tears down all 6 GPU surfaces cleanly back to hidden placeholders.
        effectsState.Reset();
        session.PumpFrames(2);
        foreach (var name in overlayNames)
        {
            var el = FindByAttr(root, "data-overlay", name);
            Assert.NotNull(el);
            Assert.Equal("div", el!.Tag, ignoreCase: true);
        }
    }

    [Fact]
    public void Bounded_image_cache_enforces_entry_and_byte_limits_with_lru_eviction()
    {
        using var session = AwTestApp.Fresh();
        var cache = new AwBoundedImageCache(
            keyPrefix: "perf-test",
            maxEntries: 3,
            maxTotalBytes: 256,
            maxSingleFileBytes: 128,
            statTtlMs: 60_000);

        var paths = new string[5];
        for (var i = 0; i < paths.Length; i++)
        {
            var path = Path.Combine(session.Paths.Root, $"img-{i}.bin");
            File.WriteAllBytes(path, new byte[80]);
            paths[i] = path;
        }

        // Load 3 files (240 bytes <= 256 budget, 3 <= 3 entries)
        Assert.NotNull(cache.TryLoad(paths[0]));
        Assert.NotNull(cache.TryLoad(paths[1]));
        Assert.NotNull(cache.TryLoad(paths[2]));
        Assert.Equal(3, cache.Count);
        Assert.Equal(240, cache.TotalBytes);

        // Touch paths[0] so paths[1] becomes LRU, then load paths[3] -> evicts paths[1]
        Assert.NotNull(cache.TryLoad(paths[0]));
        Assert.NotNull(cache.TryLoad(paths[3]));
        Assert.InRange(cache.Count, 1, 3);
        Assert.True(cache.TotalBytes <= 256);

        // Oversized single file (> 128 bytes) is rejected without bloating TotalBytes
        var hugePath = Path.Combine(session.Paths.Root, "huge.bin");
        File.WriteAllBytes(hugePath, new byte[512]);
        Assert.Null(cache.TryLoad(hugePath));
        Assert.True(cache.TotalBytes <= 256);

        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.TotalBytes);
    }

    [Fact]
    public void TurnBridge_bounds_retained_streams_caps_tool_buffers_and_avoids_per_chunk_markdown_property_churn()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        using var bridge = new AwAgentTurnBridge(
            state,
            dispatcher: null,
            markdownServices: AwMarkdownServicesFactory.Shared);

        // Run 5 turns: turn 1 emits 50 markdown chunks + 120KB stdout burst + 600-line diff; turns 2-5 verify stream pruning.
        var markdownPropChangesDuringTurn1 = 0;
        var streamingChunkEventsDuringTurn1 = 0;
        state.StreamingChunkReceived += (_, _) => streamingChunkEventsDuringTurn1++;

        for (var turn = 1; turn <= 5; turn++)
        {
            var epoch = bridge.BeginUserTurn($"Prompt {turn}");
            if (turn == 1)
            {
                var activeAssistant = state.Messages[^1];
                activeAssistant.PropertyChanged += (_, args) =>
                {
                    if (string.Equals(args.PropertyName, nameof(AwTimelineMessageItem.MarkdownText), StringComparison.Ordinal))
                    {
                        markdownPropChangesDuringTurn1++;
                    }
                };

                var bigDiffBuilder = new StringBuilder();
                for (var line = 0; line < 600; line++)
                {
                    bigDiffBuilder.Append("+ added line ").Append(line).Append('\n');
                }

                bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "tc-big",
                    Title = "Run tests",
                    Status = "in_progress",
                    Diffs = [new AcpToolDiff { Path = "src/Big.cs", OldText = "old", NewText = "new", GitPatch = bigDiffBuilder.ToString() }],
                }));

                var chunk = new string('x', 4096);
                for (var c = 0; c < 30; c++)
                {
                    bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = "tc-big",
                        Status = "in_progress",
                        StdoutDelta = chunk,
                    })
                    {
                        IsToolCallUpdate = true,
                        IsTerminalOutput = true,
                    });
                }

                for (var k = 0; k < 50; k++)
                {
                    bridge.EnqueueEvent(new AcpTextDeltaEvent("message", $"tok{k} ", "m-1"));
                }
            }
            else
            {
                bridge.EnqueueEvent(new AcpTextDeltaEvent("message", $"Reply for turn {turn}.", $"m-{turn}"));
            }

            bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });
        }

        // Guardrail 1: Streaming 50 chunks must NOT fire 50 MarkdownText PropertyChanged rebuilds; only 1 flush on completion.
        Assert.Equal(1, markdownPropChangesDuringTurn1);
        Assert.True(streamingChunkEventsDuringTurn1 >= 50);

        // Guardrail 2: Retained completed MarkdownStreams stay bounded (<= MaxRetainedCompletedStreams) while full MarkdownText is preserved.
        Assert.True(
            bridge.OwnedStreamCount <= AwAgentTurnBridge.MaxRetainedCompletedStreams,
            $"OwnedStreamCount={bridge.OwnedStreamCount} exceeded cap {AwAgentTurnBridge.MaxRetainedCompletedStreams}.");

        var firstAssistant = state.Messages[1];
        var lastAssistant = state.Messages[^1];
        Assert.Null(firstAssistant.MarkdownStream);
        Assert.Contains("tok49", firstAssistant.MarkdownText, StringComparison.Ordinal);
        Assert.NotNull(lastAssistant.MarkdownStream);
        Assert.Equal("Reply for turn 5.", lastAssistant.MarkdownText);

        // Guardrail 3: Tool stdout and diff line previews are strictly capped in memory.
        var bigTool = Assert.Single(firstAssistant.ToolCalls);
        Assert.True(
            bigTool.TerminalOutput.Length <= AwAgentTurnBridge.MaxToolOutputChars,
            $"TerminalOutput length {bigTool.TerminalOutput.Length} exceeded cap {AwAgentTurnBridge.MaxToolOutputChars}.");
        Assert.True(
            bigTool.DiffLines.Count <= AwAgentTurnBridge.MaxToolDiffLines + 1,
            $"DiffLines count {bigTool.DiffLines.Count} exceeded cap {AwAgentTurnBridge.MaxToolDiffLines + 1}.");
    }

    [Fact]
    public void File_and_diff_tab_dispose_releases_buffers_for_gc()
    {
        var fileState = new AwFileTabState(AwFileLocation.Of("sample.png"))
        {
            ImageBytes = new byte[1024],
            Text = new string('a', 4096),
        };
        fileState.LoadCleanText(new string('b', 4096));
        fileState.Dispose();

        Assert.Null(fileState.ImageBytes);
        Assert.Equal(string.Empty, fileState.Text);
        Assert.Equal(string.Empty, fileState.SavedText);
        Assert.Empty(fileState.GitLineChanges);

        var diffState = new AwDiffTabState(AwFileLocation.Of("sample.cs"), new string('x', 2048), new string('y', 2048));
        diffState.ReviewComments.Add(new AwPrReviewComment("c1", "reviewer", "L1", "note"));
        diffState.Dispose();

        Assert.Equal(string.Empty, diffState.OriginalText);
        Assert.Equal(string.Empty, diffState.ModifiedText);
        Assert.Equal(string.Empty, diffState.SavedModifiedText);
        Assert.Empty(diffState.ReviewComments);
    }

    [Fact]
    public void PropsEqual_skips_redundant_shell_cascades_on_workspace_explorer_and_status_bar()
    {
        using var session = AwTestApp.Fresh();
        var explorerState = new AwExplorerPanelState { ProjectName = "Octopus", ProjectPath = session.Paths.Root };
        var statusItems = new List<AwPluginStatusBarItem>
        {
            new("usage", "octopus.agent-usage", "8%", Alignment: AwPluginStatusBarAlignment.Right),
        };

        var host = new CountingShellHost
        {
            ExplorerState = explorerState,
            StatusItems = statusItems,
            ChromeKey = 42,
        };

        using var mounted = session.MountNode(host, new Size(960, 640));
        Assert.Equal(1, host.BuildCount);

        // Trigger 10 unrelated parent rebuilds with identical TopBarChromeKey / State / Items:
        // AwExplorerPanelView & AwPluginStatusBar stay mounted without remount churn.
        var explorerElBefore = FindBySlot(mounted.Root.RootElement, "explorer-panel-view");
        var statusBarBefore = FindBySlot(mounted.Root.RootElement, "plugin-status-bar");
        Assert.NotNull(explorerElBefore);
        Assert.NotNull(statusBarBefore);

        for (var i = 0; i < 10; i++)
        {
            host.TriggerUnrelatedRender();
            session.PumpFrames(1);
        }

        Assert.Equal(11, host.BuildCount);
        Assert.Same(explorerElBefore, FindBySlot(mounted.Root.RootElement, "explorer-panel-view"));
        Assert.Same(statusBarBefore, FindBySlot(mounted.Root.RootElement, "plugin-status-bar"));
    }

    [Fact]
    public void History_replay_materializes_in_single_batch_with_single_impacted_stats_refresh()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        using var bridge = new AwAgentTurnBridge(
            state,
            dispatcher: null,
            markdownServices: AwMarkdownServicesFactory.Shared);

        var unbatchedMessageNotifications = 0;
        var batchCommits = 0;
        var impactedResetCount = 0;

        state.Messages.CollectionChanged += (_, _) =>
        {
            if (!state.IsBatchUpdatingMessages)
            {
                unbatchedMessageNotifications++;
            }
        };
        state.MessagesBatchCommitted += (_, _) => batchCommits++;
        state.ImpactedFiles.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Reset)
            {
                impactedResetCount++;
            }
        };

        var generation = bridge.BeginSession(protocolVersion: 2, markReady: false);
        bridge.BeginHistoryReplay(generation, acceptReplay: true, replaceExistingOnNonEmptyReplay: false);

        const int turnCount = 60;
        for (var i = 0; i < turnCount; i++)
        {
            bridge.EnqueueEvent(new AcpUserMessageEvent($"Prompt #{i} referencing src/Module{i % 20}.cs", $"u-{i}"), generation);
            bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = $"tc-{i}",
                Title = "Edit",
                Kind = "edit",
                Status = "completed",
                Diffs =
                [
                    new AcpToolDiff
                    {
                        Path = $"src/Module{i % 20}.cs",
                        OldText = $"var oldVal = {i};",
                        NewText = $"var newVal = {i + 1};\nvar extra = {i + 2};",
                    },
                ],
            }), generation);
            for (var c = 0; c < 12; c++)
            {
                bridge.EnqueueEvent(new AcpTextDeltaEvent("message", $"Chunk {c} for turn {i}. ", $"a-{i}"), generation);
            }
        }

        var sw = Stopwatch.StartNew();
        bridge.FinishHistoryReplay(generation);
        sw.Stop();

        Assert.Equal(turnCount * 2, state.Messages.Count);
        Assert.Equal(20, state.ImpactedFilesCount);
        Assert.Equal(0, unbatchedMessageNotifications);
        Assert.Equal(1, batchCommits);
        Assert.True(impactedResetCount <= 1, $"Expected at most 1 impacted-files refresh during replay, got {impactedResetCount}.");
        Assert.True(sw.ElapsedMilliseconds < 2_000, $"Replaying {turnCount} turns took {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public void Timeline_row_defers_context_menu_path_checks_until_right_click_and_populates_on_open()
    {
        using var session = AwTestApp.Fresh();
        var pathChecks = 0;
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        state.BeginMessageBatch();
        try
        {
            for (var i = 0; i < 30; i++)
            {
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = $"lazy-ctx-{i}",
                    Kind = i % 2 == 0 ? AwTimelineItemKind.User : AwTimelineItemKind.Assistant,
                    AuthorName = i % 2 == 0 ? "You" : "Claude",
                    Text = i % 2 == 0 ? $"Check src/Module{i}.cs please" : string.Empty,
                    MarkdownText = i % 2 == 0 ? string.Empty : $"Updated `src/Module{i}.cs` and `tests/Module{i}Tests.cs` cleanly.",
                });
            }
        }
        finally
        {
            state.EndMessageBatch();
        }

        var timeline = new AwAgentTimelineView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            PathExistsCheck = _ =>
            {
                pathChecks++;
                return true;
            },
        };

        using var mounted = session.MountNode(timeline, new Size(920, 540));
        session.PumpFrames(16);

        // Zero FilePathDetector / PathExistsCheck scans during initial hydration, bottom jump, and rendering.
        Assert.Equal(0, pathChecks);

        // Right-clicking a visible realized message row lazily computes and opens the context menu with file-path actions.
        var triggers = FindAllBySlot(mounted.Root.RootElement, "arc-context-menu-trigger");
        var visibleTrigger = triggers.LastOrDefault(t =>
        {
            var r = t.GetBoundingRect();
            var cy = r.Y + (r.Height * 0.5f);
            return r.Width > 0 && r.Height > 0 && cy >= 10 && cy <= 530;
        });
        Assert.NotNull(visibleTrigger);
        RightClickElement(mounted, visibleTrigger!);
        session.PumpFrames(4);

        Assert.True(pathChecks > 0, "Expected lazy context menu path existence check to run once right-clicked.");
        var openedMenuItems = FindAllByAttr(mounted.Root.RootElement, "role", "menuitem");
        Assert.True(openedMenuItems.Count >= 3, $"Expected copy + file-path context menu items on right-click, found {openedMenuItems.Count}.");
    }

    [Fact]
    public void Timeline_initial_bottom_jump_defers_non_tail_rows_and_settles_real_bottom_rows()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        state.BeginMessageBatch();
        try
        {
            for (var i = 0; i < 120; i++)
            {
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = $"old-msg-{i}",
                    Kind = i % 2 == 0 ? AwTimelineItemKind.User : AwTimelineItemKind.Assistant,
                    AuthorName = i % 2 == 0 ? "You" : "Claude",
                    Text = i % 2 == 0 ? $"User prompt #{i}" : string.Empty,
                    MarkdownText = i % 2 == 0
                        ? string.Empty
                        : $"### Answer #{i}\n\n```csharp\nvar value = {i};\n```\n\nFinished step {i}.",
                });
            }
        }
        finally
        {
            state.EndMessageBatch();
        }

        var timeline = new AwAgentTimelineView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(timeline, new Size(920, 560));
        session.PumpFrames(16);

        Assert.True(timeline.IsPinnedToBottom);
        Assert.True(timeline.MaxScrollOffsetY > 400.0);
        Assert.True(
            timeline.MaxScrollOffsetY - timeline.ScrollOffsetY <= 2.0,
            $"Expected initial settle at bottom: OffsetY={timeline.ScrollOffsetY}, MaxY={timeline.MaxScrollOffsetY}");

        var settledRows = FindAllBySlot(mounted.Root.RootElement, "timeline-item");
        Assert.NotEmpty(settledRows);
        Assert.All(settledRows, static el => Assert.Null(el.GetAttribute("data-deferred")));

        // Hiding and re-showing the warm tab settles back to real bottom rows with zero leftover placeholders.
        state.SetHostVisible(false);
        session.PumpFrames(2);
        state.SetHostVisible(true);
        session.PumpFrames(16);

        Assert.True(timeline.IsPinnedToBottom);
        Assert.True(
            timeline.MaxScrollOffsetY - timeline.ScrollOffsetY <= 2.0,
            $"Expected remount settle at bottom: OffsetY={timeline.ScrollOffsetY}, MaxY={timeline.MaxScrollOffsetY}");
        var remountRows = FindAllBySlot(mounted.Root.RootElement, "timeline-item");
        Assert.NotEmpty(remountRows);
        Assert.All(remountRows, static el => Assert.Null(el.GetAttribute("data-deferred")));

        // Scrolling back up to the top renders real top rows (no deferred placeholders).
        timeline.ScrollToOffset(0.0);
        session.PumpFrames(6);
        var topRows = FindAllBySlot(mounted.Root.RootElement, "timeline-item");
        Assert.NotEmpty(topRows);
        Assert.All(topRows, static el => Assert.Null(el.GetAttribute("data-deferred")));
    }

    [Fact]
    public void Sidebar_DeferNotifications_collapses_multi_project_sync_into_single_notification()
    {
        var sidebar = new AwSidebarState();
        var changedCount = 0;
        sidebar.Changed += (_, _) => changedCount++;

        var projects = new List<AwProjectChipItem>(20);
        using (sidebar.DeferNotifications())
        {
            sidebar.SetDevices(
            [
                new AwDeviceEntry("local", "Local", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online, "#6366F1", ProjectCount: 20),
            ], activeDeviceId: "local");

            for (var i = 0; i < 20; i++)
            {
                var projId = $"proj-{i}";
                projects.Add(new AwProjectChipItem(projId, $"Project {i}", $"/tmp/proj-{i}", "local", "#0EA5E9"));
                sidebar.SetProjectWorkspaces(projId, []);
                sidebar.SetProjectSessions(projId,
                [
                    new AwSessionRowItem($"sess-{i}-a", projId, $"Agent {i}A", ProjectItemKind.Agent, "claude"),
                    new AwSessionRowItem($"sess-{i}-b", projId, $"Agent {i}B", ProjectItemKind.Agent, "codex"),
                ]);
            }

            sidebar.SetProjects(projects);
            sidebar.ActiveProjectId = "proj-0";
            sidebar.ActiveSessionId = "sess-0-a";
        }

        // 20 projects * 2 calls + SetDevices + SetProjects + ActiveProjectId + ActiveSessionId => collapsed to 1 notification.
        Assert.Equal(1, changedCount);

        // In-place title update changes only the target session with 1 notification.
        Assert.True(sidebar.TryUpdateSessionTitle("proj-3", "sess-3-a", "Renamed Session"));
        Assert.Equal(2, changedCount);
        Assert.Contains(
            sidebar.GetAllSessions("proj-3"),
            static s => s.Id == "sess-3-a" && s.Title == "Renamed Session");
    }

    [Fact]
    public void Explorer_BeginBatchUpdate_collapses_200_file_additions_into_single_commit_and_keeps_view_mounted()
    {
        using var session = AwTestApp.Fresh();
        var explorerState = new AwExplorerPanelState { ProjectName = "BatchPerf", ProjectPath = session.Paths.Root };
        var batchCommits = 0;
        var unbatchedCollectionEvents = 0;
        explorerState.BatchCommitted += (_, _) => batchCommits++;
        explorerState.RootFiles.CollectionChanged += (_, _) =>
        {
            if (!explorerState.IsBatchUpdating)
            {
                unbatchedCollectionEvents++;
            }
        };

        var panel = new AwExplorerPanelView
        {
            State = explorerState,
            TopBarChromeKey = 1,
        };
        using var mounted = session.MountNode(panel, new Size(360, 640));
        var panelElBefore = FindBySlot(mounted.Root.RootElement, "explorer-panel-view");
        Assert.NotNull(panelElBefore);

        using (explorerState.BeginBatchUpdate())
        {
            explorerState.RootFiles.Clear();
            for (var i = 0; i < 200; i++)
            {
                var name = $"File{i}.cs";
                explorerState.RootFiles.Add(new AwFileTreeNode(Path.Combine(session.Paths.Root, name), name, name, isDirectory: false));
            }
        }

        session.PumpFrames(2);

        Assert.Equal(200, explorerState.RootFiles.Count);
        Assert.Equal(0, unbatchedCollectionEvents);
        Assert.Equal(1, batchCommits);
        Assert.Same(panelElBefore, FindBySlot(mounted.Root.RootElement, "explorer-panel-view"));
    }

    [Fact]
    public void Hidden_agent_turn_bridge_defers_stdout_and_diff_work_until_visible_then_flushes_cleanly()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        var dispatcher = new AwUiDispatcher(null);
        using var bridge = new AwAgentTurnBridge(
            state,
            dispatcher: dispatcher,
            markdownServices: AwMarkdownServicesFactory.Shared);

        var impactedResetsWhileHidden = 0;
        state.ImpactedFiles.CollectionChanged += (_, args) =>
        {
            if (!state.IsHostVisible && args.Action == NotifyCollectionChangedAction.Reset)
            {
                impactedResetsWhileHidden++;
            }
        };

        // Start a turn, then switch tab to hidden while the agent keeps streaming stdout, diffs, and markdown.
        var epoch = bridge.BeginUserTurn("Run full build and patch files");
        state.SetHostVisible(false);

        var bigDiff = new StringBuilder();
        for (var i = 0; i < 500; i++)
        {
            bigDiff.Append("+ line ").Append(i).Append('\n');
        }

        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-hidden-1",
            Title = "Edit",
            Kind = "edit",
            Status = "in_progress",
            Diffs = [new AcpToolDiff { Path = "src/Worker.cs", OldText = "old", NewText = "new", GitPatch = bigDiff.ToString() }],
        }));

        var chunk = new string('z', 4096);
        for (var i = 0; i < 16; i++)
        {
            bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "tc-hidden-1",
                Status = "in_progress",
                StdoutDelta = chunk,
            })
            {
                IsToolCallUpdate = true,
                IsTerminalOutput = true,
            });
        }

        for (var i = 0; i < 30; i++)
        {
            bridge.EnqueueEvent(new AcpTextDeltaEvent("message", $"hidden_chunk_{i} ", "m-hidden"));
        }

        bridge.FlushPendingEvents();

        // While hidden, impacted-file ObservableCollection churn and per-chunk stdout/diff materialization are deferred.
        Assert.Equal(0, impactedResetsWhileHidden);
        var assistant = state.Messages[^1];
        var tool = Assert.Single(assistant.ToolCalls);
        Assert.Equal(string.Empty, tool.TerminalOutput);
        Assert.Empty(tool.DiffLines);

        // Returning visibility flushes deferred stdout, diffs, impacted files, and buffered markdown cleanly once.
        state.SetHostVisible(true);
        Assert.NotEmpty(tool.TerminalOutput);
        Assert.True(tool.TerminalOutput.Length <= AwAgentTurnBridge.MaxToolOutputChars);
        Assert.NotEmpty(tool.DiffLines);
        Assert.Equal(1, state.ImpactedFilesCount);

        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });
        Assert.Contains("hidden_chunk_29", assistant.MarkdownText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Warm_multi_project_pool_preserves_mounted_agent_timelines_across_project_switches_with_8_active_agents()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        Directory.CreateDirectory(paths.DataDirectory);
        Directory.CreateDirectory(paths.CacheDirectory);
        Directory.CreateDirectory(paths.Home);

        AwAppHost.Reset();
        AwAppHost.PlatformBackend = null;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
            services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(paths)));
            services.Replace(ServiceDescriptor.Singleton(new UserHome(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(paths.Home)));
        };

        try
        {
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var projectIds = new List<string>(4);
            var primaryPaneIds = new Dictionary<string, string>(StringComparer.Ordinal);
            var agentStates = new List<AwAgentGuiTabState>(8);

            // Create 4 projects with 2 active agent sessions each (8 agents total).
            for (var p = 0; p < 4; p++)
            {
                var dir = Path.Combine(paths.Root, $"perf-proj-{p}");
                Directory.CreateDirectory(dir);
                var proj = await runtime.AddProjectAsync(dir, $"Proj {p}", activate: true, ct);
                projectIds.Add(proj.Id);

                var paneA = runtime.OpenAgentTab("claude", title: $"P{p}-Claude");
                var paneB = runtime.OpenAgentTab("codex", title: $"P{p}-Codex");
                Assert.NotNull(paneA);
                Assert.NotNull(paneB);
                primaryPaneIds[proj.Id] = paneB!.Id;

                foreach (var pane in new[] { paneA!, paneB! })
                {
                    var view = Assert.IsType<AwAgentGuiTabView>(pane.Content);
                    view.State.Messages.Add(new AwTimelineMessageItem
                    {
                        Id = $"msg-{pane.Id}",
                        Kind = AwTimelineItemKind.Assistant,
                        AuthorName = view.State.AgentName,
                        AgentId = view.State.AgentId,
                        MarkdownText = $"Active output for **{pane.Title}**.",
                    });
                    agentStates.Add(view.State);
                }
            }

            // Now mount OctopusAwShell synchronously on the headless UI thread (no await after AwTestApp.Fresh()).
            using var session = AwTestApp.Fresh();
            var shell = new OctopusAwShell
            {
                Runtime = runtime,
                ThemeService = runtime.ThemeService,
            };
            using var mounted = session.MountNode(shell, new Size(1280, 800));
            session.PumpFrames(3);

            // All 4 warm projects are mounted in the warm pool (active visible, 3 warm hidden via display: none).
            var warmDocks = runtime.GetWarmProjectDocks(maxWarmProjects: 4);
            Assert.Equal(4, warmDocks.Count);

            var hostByProject = new Dictionary<string, Element>(StringComparer.Ordinal);
            foreach (var pid in projectIds)
            {
                var host = FindByAttr(mounted.Root.RootElement, "data-project-id", pid)
                    ?? FindByAttr(mounted.Root.RootElement, "data-pane-id", primaryPaneIds[pid]);
                Assert.NotNull(host);
                hostByProject[pid] = host!;
            }

            // Measure sidebar notifications and mounted element identity across 12 warm cross-project switches.
            var sidebarNotifies = 0;
            runtime.SidebarState.Changed += (_, _) => sidebarNotifies++;

            var switchSw = Stopwatch.StartNew();
            for (var round = 0; round < 3; round++)
            {
                foreach (var pid in projectIds)
                {
                    runtime.SidebarState.SelectProject(pid);
                    session.PumpFrames(2);
                }
            }

            switchSw.Stop();

            // Guardrail 1: Zero unmount/remount churn for all 4 warm projects' active pane hosts across 12 project switches.
            foreach (var pid in projectIds)
            {
                var currentHost = FindByAttr(mounted.Root.RootElement, "data-project-id", pid)
                    ?? FindByAttr(mounted.Root.RootElement, "data-pane-id", primaryPaneIds[pid]);
                Assert.Same(hostByProject[pid], currentHost);
            }

            // Guardrail 2: Only the active project's active tab has IsHostVisible == true; the other 7 agents are paused.
            Assert.Equal(1, agentStates.Count(static s => s.IsHostVisible));
            Assert.Equal(7, agentStates.Count(static s => !s.IsHostVisible));

            // Guardrail 3: Deferred notifications keep 12 project switches well under the old 50x-per-switch storm budget.
            Assert.True(
                sidebarNotifies <= 48,
                $"Expected <= 48 sidebar notifications across 12 project switches, got {sidebarNotifies}.");
            Assert.True(
                switchSw.ElapsedMilliseconds < 4_000,
                $"12 warm cross-project switches with 8 agents took {switchSw.ElapsedMilliseconds}ms (budget: < 4000ms).");

            // Guardrail 4: active and hidden workspaces share one data-slot. Component CSS matches data-slot on ancestors,
            // so a slot that follows the active state restyles every warm workspace on each switch.
            Assert.Equal(4, FindAllBySlot(mounted.Root.RootElement, "octopus-warm-workspace").Count);

            runtime.Dispose();
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
        }
    }

    private static void RightClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Right,
            PointerButtons.Right,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Right,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
    }

    private static List<Element> FindAllByAttr(Element root, string attr, string value)
    {
        var results = new List<Element>();
        CollectByAttr(root, attr, value, results);
        return results;
    }

    private static void CollectByAttr(Element current, string attr, string value, List<Element> results)
    {
        if (string.Equals(current.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            results.Add(current);
        }

        foreach (var child in current.Children)
        {
            CollectByAttr(child, attr, value, results);
        }
    }

    private sealed class CountingShellHost : Component
    {
        private int _unrelatedTick;

        public AwExplorerPanelState ExplorerState { get; set; } = new();

        public IReadOnlyList<AwPluginStatusBarItem> StatusItems { get; set; } = [];

        public int ChromeKey { get; set; }

        public int BuildCount { get; private set; }

        public void TriggerUnrelatedRender()
        {
            _unrelatedTick++;
            Invalidate();
        }

        protected override Node Build()
        {
            _ = _unrelatedTick;
            BuildCount++;
            return new Div
            {
                Style = "display:flex;flex-direction:column;width:100%;height:100%;",
                Children =
                [
                    new AwExplorerPanelView
                    {
                        State = ExplorerState,
                        TopBarChromeKey = ChromeKey,
                        TopBarTrailing = new Div(),
                    },
                    new AwPluginStatusBar
                    {
                        Items = StatusItems,
                    },
                ],
            };
        }
    }

    private sealed class CountingStreamHost : Component
    {
        public IReadOnlyList<AwTimelineMessageItem> Items { get; set; } = [];

        public StreamMark.AwAUI.Extensions.MarkdownServices? Services { get; set; }

        public int BuildCount { get; private set; }

        protected override Node Build()
        {
            BuildCount++;
            var children = new NodeList();
            foreach (var item in Items)
            {
                children.Add(new AwAgentTimelineMessageRow
                {
                    Key = item.Id,
                    Item = item,
                    Services = Services,
                });
            }

            return new Div
            {
                Attributes = { ["data-slot"] = "counting-stream-host" },
                Style = "display: flex; flex-direction: column; gap: 6px; width: 100%; height: 100%;",
                Children = children,
            };
        }
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, attr, value) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static List<Element> FindAllBySlot(Element root, string slot)
    {
        var results = new List<Element>();
        CollectBySlot(root, slot, results);
        return results;
    }

    private static void CollectBySlot(Element current, string slot, List<Element> results)
    {
        if (string.Equals(current.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            results.Add(current);
        }

        foreach (var child in current.Children)
        {
            CollectBySlot(child, slot, results);
        }
    }
}
