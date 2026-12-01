using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Regression tests for Issue #99 (view full tool output & full diff when timeline inline view is truncated).</summary>
public sealed class TimelineFullOutputTests
{
    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate(), $"Condition did not become true within {timeoutMs} ms.");
    }

    [Fact]
    public void Small_output_and_small_diff_do_not_spill_or_mark_truncated()
    {
        var spillDir = Path.Combine(Path.GetTempPath(), "octopus-spill-test-" + Guid.NewGuid().ToString("N"));
        using var spill = new ToolOutputSpillStore(spillDir);
        using var tool = new ToolCallItemViewModel("t-small", spillStore: spill);

        tool.Apply(new AcpToolCallUpdate
        {
            ToolCallId = "t-small",
            Kind = "edit",
            Status = "completed",
            Stdout = "short stdout\nline 2",
            Diffs = [new AcpToolDiff { Path = "Program.cs", OldText = "a\nb", NewText = "a\nc" }],
        });

        Assert.False(tool.IsOutputTruncated);
        Assert.False(tool.IsDiffTruncated);
        Assert.False(tool.CanViewFullOutput);
        Assert.False(tool.CanViewFullDiff);
        Assert.False(tool.CanExportRaw);
        Assert.Null(tool.FullOutputPath);
        Assert.Null(tool.FullDiffPath);
        Assert.False(Directory.Exists(spillDir));
    }

    [Fact]
    public void Large_stdout_exceeding_32KB_stays_bounded_inline_and_spills_full_content_without_middle_loss()
    {
        var spillDir = Path.Combine(Path.GetTempPath(), "octopus-spill-test-" + Guid.NewGuid().ToString("N"));
        using var spill = new ToolOutputSpillStore(spillDir);
        ToolCallItemViewModel? openedOutputTool = null;
        ToolCallItemViewModel? exportedTool = null;

        using var tool = new ToolCallItemViewModel(
            "t-big-stdout",
            spillStore: spill,
            openFullOutput: t => openedOutputTool = t,
            exportRaw: t => exportedTool = t);

        var lines = Enumerable.Range(0, 1200)
            .Select(i => $"LINE-{i:D4}: " + new string((char)('a' + (i % 26)), 40))
            .ToArray();
        var fullStdout = string.Join("\n", lines);
        Assert.True(fullStdout.Length > ToolCallItemViewModel.MaxOutputChars);

        tool.Apply(new AcpToolCallUpdate
        {
            ToolCallId = "t-big-stdout",
            Kind = "execute",
            Status = "completed",
            Stdout = fullStdout,
        });

        // Inline view remains strictly bounded while middle content is truncated inline.
        Assert.NotNull(tool.Stdout);
        Assert.True(tool.Stdout!.Length <= ToolCallItemViewModel.MaxOutputChars + 64);
        Assert.Contains("chars truncated", tool.Stdout);
        Assert.DoesNotContain("LINE-0600:", tool.Stdout);

        // Full output is spilled and accessible intact.
        Assert.True(tool.IsOutputTruncated);
        Assert.False(tool.IsDiffTruncated);
        Assert.True(tool.CanViewFullOutput);
        Assert.True(tool.CanExportRaw);
        Assert.NotNull(tool.FullOutputPath);
        Assert.True(File.Exists(tool.FullOutputPath));

        var recovered = tool.ReadFullOutput();
        Assert.Equal(fullStdout, recovered);
        Assert.Contains("LINE-0000:", recovered);
        Assert.Contains("LINE-0600:", recovered);
        Assert.Contains("LINE-1199:", recovered);

        tool.ViewFullOutputCommand.Execute(null);
        Assert.Same(tool, openedOutputTool);

        tool.ExportRawCommand.Execute(null);
        Assert.Same(tool, exportedTool);

        spill.Dispose();
        Assert.False(Directory.Exists(spillDir));
    }

    [Fact]
    public void Incremental_text_outputs_crossing_32KB_preserve_all_chunks_in_spill_file()
    {
        var spillDir = Path.Combine(Path.GetTempPath(), "octopus-spill-inc-" + Guid.NewGuid().ToString("N"));
        using var spill = new ToolOutputSpillStore(spillDir);
        using var tool = new ToolCallItemViewModel("t-inc", spillStore: spill);

        var chunk1 = "CHUNK1-START-" + new string('1', 20_000) + "-CHUNK1-END";
        var chunk2 = "CHUNK2-MID-" + new string('2', 20_000) + "-CHUNK2-END";
        var chunk3 = "CHUNK3-TAIL-" + new string('3', 5_000) + "-CHUNK3-END";

        tool.Apply(new AcpToolCallUpdate
        {
            ToolCallId = "t-inc",
            Status = "in_progress",
            TextOutputs = [chunk1],
        });
        Assert.False(tool.IsOutputTruncated);

        tool.Apply(new AcpToolCallUpdate
        {
            ToolCallId = "t-inc",
            Status = "in_progress",
            TextOutputs = [chunk2],
        });
        Assert.True(tool.IsOutputTruncated);

        tool.Apply(new AcpToolCallUpdate
        {
            ToolCallId = "t-inc",
            Status = "completed",
            TextOutputs = [chunk3],
        });

        Assert.True(tool.OutputText.Length <= ToolCallItemViewModel.MaxOutputChars + 64);
        Assert.Contains("chars truncated", tool.OutputText);

        var recovered = tool.ReadFullOutput();
        Assert.Equal($"{chunk1}\n{chunk2}\n{chunk3}", recovered);
    }

    [Fact]
    public void Large_diff_over_120_lines_and_over_16KB_bounds_inline_diff_and_spills_full_diff()
    {
        var spillDir = Path.Combine(Path.GetTempPath(), "octopus-spill-diff-" + Guid.NewGuid().ToString("N"));
        using var spill = new ToolOutputSpillStore(spillDir);
        ToolCallItemViewModel? openedDiffTool = null;
        ToolCallItemViewModel? exportedDiffTool = null;

        using var tool = new ToolCallItemViewModel(
            "t-big-diff",
            spillStore: spill,
            openFullDiff: t => openedDiffTool = t,
            exportRaw: t => exportedDiffTool = t);

        var oldText = string.Join("\n", Enumerable.Range(0, 260).Select(i => $"old-line-{i:D3}-" + new string('x', 40)));
        var newText = string.Join("\n", Enumerable.Range(0, 260).Select(i => $"new-line-{i:D3}-" + new string('y', 40)));
        Assert.True(oldText.Length + newText.Length > ToolCallItemViewModel.MaxRetainedRawDiffChars);

        tool.Apply(new AcpToolCallUpdate
        {
            ToolCallId = "t-big-diff",
            Kind = "edit",
            Status = "completed",
            Diffs = [new AcpToolDiff { Path = "src/BigFile.cs", OldText = oldText, NewText = newText }],
        });

        tool.IsExpanded = true;

        // Inline DiffLines stays bounded to <= MaxDiffLines + 1 overflow marker line.
        Assert.True(tool.DiffLines.Count <= ToolCallItemViewModel.MaxDiffLines + 1);
        Assert.Contains(tool.DiffLines, l => l.Text.Contains("more lines", StringComparison.Ordinal));

        // Full diff is spilled intact without middle loss.
        Assert.True(tool.IsDiffTruncated);
        Assert.False(tool.IsOutputTruncated);
        Assert.True(tool.CanViewFullDiff);
        Assert.True(tool.CanExportRaw);
        Assert.NotNull(tool.FullDiffPath);
        Assert.True(File.Exists(tool.FullDiffPath));

        var fullDiff = tool.ReadFullDiff();
        Assert.NotNull(fullDiff);
        Assert.Contains("--- a/src/BigFile.cs", fullDiff);
        Assert.Contains("+++ b/src/BigFile.cs", fullDiff);
        Assert.Contains("-old-line-130-", fullDiff);
        Assert.Contains("+new-line-130-", fullDiff);
        Assert.Contains("+new-line-259-", fullDiff);

        tool.ViewFullDiffCommand.Execute(null);
        Assert.Same(tool, openedDiffTool);

        tool.ExportRawCommand.Execute(null);
        Assert.Same(tool, exportedDiffTool);
    }

    [Fact]
    public void Diff_over_120_lines_but_under_16KB_still_marks_diff_truncated_and_spills_full_diff()
    {
        var spillDir = Path.Combine(Path.GetTempPath(), "octopus-spill-lines-" + Guid.NewGuid().ToString("N"));
        using var spill = new ToolOutputSpillStore(spillDir);
        using var tool = new ToolCallItemViewModel("t-many-lines", spillStore: spill);

        var oldText = string.Join("\n", Enumerable.Range(0, 150).Select(i => $"a{i}"));
        var newText = string.Join("\n", Enumerable.Range(0, 150).Select(i => $"b{i}"));
        Assert.True(oldText.Length + newText.Length < ToolCallItemViewModel.MaxRetainedRawDiffChars);

        tool.Apply(new AcpToolCallUpdate
        {
            ToolCallId = "t-many-lines",
            Kind = "edit",
            Status = "completed",
            Diffs = [new AcpToolDiff { Path = "short.txt", OldText = oldText, NewText = newText }],
        });

        Assert.True(tool.IsDiffTruncated);
        var fullDiff = tool.ReadFullDiff();
        Assert.NotNull(fullDiff);
        Assert.Contains("-a149", fullDiff);
        Assert.Contains("+b149", fullDiff);
    }

    [AvaloniaFact]
    public async Task AgentGui_tab_opens_spilled_full_output_and_diff_in_file_tabs_and_cleans_up_on_dispose()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-full-out-tab-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var bigStdout = string.Join("\n", Enumerable.Range(0, 1000).Select(i => $"OUT-{i:D4}-" + new string('z', 40)));
        var bigOld = string.Join("\n", Enumerable.Range(0, 180).Select(i => $"old-{i:D3}"));
        var bigNew = string.Join("\n", Enumerable.Range(0, 180).Select(i => $"new-{i:D3}"));

        fakeFactory.ConfigureNext = session =>
        {
            session.PromptHandler = (s, _, _, _) =>
            {
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "exec-full",
                    Kind = "execute",
                    Title = "Run large check",
                    Command = "dotnet test",
                    Status = "completed",
                    ExitCode = 0,
                    Stdout = bigStdout,
                }));
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "edit-full",
                    Kind = "edit",
                    Title = "Edit large file",
                    Status = "completed",
                    Diffs = [new AcpToolDiff { Path = "Large.cs", OldText = bigOld, NewText = bigNew }],
                }));
                s.Emit(new AcpTextDeltaEvent("assistant", "Done.", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "full-out-test");
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();
        var item = opener.OpenAgent("opencode")!;
        var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 720, Content = view };
        window.Show();

        string? spillOutPath = null;
        string? spillDiffPath = null;
        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);

            vm.InputText = "Run big tools";
            await vm.SendPromptAsync();

            var turn = vm.Timeline.OfType<AssistantTurnItem>().Single();
            Assert.Equal(2, turn.ToolCalls.Count);
            var execTool = turn.ToolCalls[0];
            var diffTool = turn.ToolCalls[1];

            Assert.True(execTool.IsOutputTruncated);
            Assert.True(execTool.CanViewFullOutput);
            Assert.True(diffTool.IsDiffTruncated);
            Assert.True(diffTool.CanViewFullDiff);

            spillOutPath = execTool.FullOutputPath;
            spillDiffPath = diffTool.FullDiffPath;
            Assert.NotNull(spillOutPath);
            Assert.NotNull(spillDiffPath);
            Assert.True(File.Exists(spillOutPath));
            Assert.True(File.Exists(spillDiffPath));

            // Expand work area & tool in UI and verify View Full Output / View Full Diff / Export Raw buttons exist.
            turn.ToggleWorkExpandedCommand.Execute(null);
            var step = turn.ExpandedWorkSteps!.First(s => ReferenceEquals(s.Tool, execTool));
            step.ToggleExpandedCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var viewFullBtn = view.GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => ReferenceEquals(b.DataContext, execTool)
                    && Equals(b.Content, AgentGuiLabels.ViewFullOutput));
            Assert.NotNull(viewFullBtn);
            Assert.True(viewFullBtn!.IsVisible);

            // Invoke ViewFullOutput & ViewFullDiff and verify file tabs open for the spill files.
            execTool.ViewFullOutputCommand.Execute(null);
            diffTool.ViewFullDiffCommand.Execute(null);

            Assert.Contains(project.Items, i => i.Kind == ProjectItemKind.File && i.FilePath == spillOutPath);
            Assert.Contains(project.Items, i => i.Kind == ProjectItemKind.File && i.FilePath == spillDiffPath);

            // Export raw via picker.
            var rawExportTarget = Path.Combine(tempDir, "exported-raw.log");
            var pickers = AppHost.Get<FakePickerService>();
            pickers.SavePath = rawExportTarget;
            var saved = await vm.ExportToolRawAsync(execTool);
            Assert.Equal(rawExportTarget, saved);
            Assert.Equal(bigStdout, await File.ReadAllTextAsync(rawExportTarget));
        }
        finally
        {
            window.Close();
            vm.Dispose();
            Assert.False(File.Exists(spillOutPath));
            Assert.False(File.Exists(spillDiffPath));
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
