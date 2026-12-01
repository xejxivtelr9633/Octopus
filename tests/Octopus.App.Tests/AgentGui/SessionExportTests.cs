using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Sessions;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Explorer.Sessions;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Regression tests for Issue #100 (export session transcript to Markdown / JSON / self-contained HTML).</summary>
public sealed class SessionExportTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);

    private static SessionExportDocument BuildSampleDocument()
    {
        var meta = new SessionExportMetadata(
            Title: "Fix auth and export",
            SessionId: "sess-123",
            Project: "Octopus",
            WorkingDirectory: "/Users/alice/code/Octopus",
            GitBranch: "feat/export",
            AgentId: "claude",
            AgentName: "Claude Code",
            Model: "claude-opus-4-5",
            StartedAt: T0,
            UpdatedAt: T0.AddMinutes(5),
            ExportedAt: T0.AddMinutes(6),
            ContextUsedTokens: 12_500,
            ContextSizeTokens: 200_000,
            CostAmount: 0.125,
            CostCurrency: "USD");

        var tool1 = new SessionExportToolCall(
            ToolCallId: "tool-1",
            Title: "Run tests",
            Kind: "execute",
            Status: "completed",
            Command: "OPENAI_KEY=sk-proj-abc1234567890abcdef123456 curl -H \"Authorization: Bearer tok_supersecret987654\"",
            ExitCode: 0,
            OutputSummary: "Summary output in /Users/alice/code/Octopus/test.log",
            FullOutput: "Full line 1\nFull middle secret ghp_1234567890abcdef1234567890\nFull AWS AKIAIOSFODNN7EXAMPLE\nFull line N",
            Diff: "--- a/Auth.cs\n+++ b/Auth.cs\n@@ -1,2 +1,2 @@\n-old\n+new",
            PrimaryPath: "/Users/alice/code/Octopus/Auth.cs",
            AddedLines: 1,
            RemovedLines: 1,
            Files: ["/Users/alice/code/Octopus/Auth.cs"]);

        var turns = new List<SessionExportTurn>
        {
            new("user", "Check /Users/alice/secrets and fix auth.", Timestamp: T0),
            new("assistant", "## Done\n\nUpdated **Auth.cs** and verified tests.", Timestamp: T0.AddMinutes(1), Thought: "Thinking through auth", ToolCalls: [tool1]),
        };

        return new SessionExportDocument(meta, turns);
    }

    [Fact]
    public void Markdown_export_includes_metadata_turns_tools_and_redacts_secrets_by_default()
    {
        var doc = BuildSampleDocument();
        var md = SessionTranscriptExporter.Export(doc, new SessionExportOptions(
            Format: SessionExportFormat.Markdown,
            HomeDirectory: "/Users/alice"));

        // Metadata header
        Assert.Contains("# Fix auth and export", md);
        Assert.Contains("Octopus", md);
        Assert.Contains("feat/export", md);
        Assert.Contains("Claude Code", md);
        Assert.Contains("claude-opus-4-5", md);
        Assert.Contains("12,500 / 200,000 tokens", md);
        Assert.Contains("0.125 USD", md);

        // Home directory masked
        Assert.Contains("~/code/Octopus", md);
        Assert.Contains("~/secrets", md);
        Assert.DoesNotContain("/Users/alice", md);

        // Secrets redacted
        Assert.DoesNotContain("sk-proj-abc1234567890abcdef123456", md);
        Assert.DoesNotContain("tok_supersecret987654", md);
        Assert.Contains("Bearer [REDACTED]", md);

        // Turns & tool calls (Summary mode by default)
        Assert.Contains("## User", md);
        Assert.Contains("## Assistant", md);
        Assert.Contains("Updated **Auth.cs**", md);
        Assert.Contains("Run tests", md);
        Assert.Contains("exit 0", md);
        Assert.Contains("Summary output", md);
        Assert.DoesNotContain("Full middle secret", md);
        Assert.Contains("```diff", md);
    }

    [Fact]
    public void Json_export_is_valid_structured_json_and_respects_redaction_and_options()
    {
        var doc = BuildSampleDocument();
        var json = SessionTranscriptExporter.Export(doc, new SessionExportOptions(
            Format: SessionExportFormat.Json,
            RedactSecrets: true,
            MaskHomeDirectory: true,
            ToolOutputMode: SessionExportToolOutputMode.Full,
            IncludeDiffs: true,
            HomeDirectory: "/Users/alice"));

        const string expected = """
            {
              "metadata": {
                "title": "Fix auth and export",
                "sessionId": "sess-123",
                "project": "Octopus",
                "workingDirectory": "~/code/Octopus",
                "gitBranch": "feat/export",
                "agentId": "claude",
                "agentName": "Claude Code",
                "model": "claude-opus-4-5",
                "startedAt": "2026-11-30T10:00:00+00:00",
                "updatedAt": "2026-11-30T10:05:00+00:00",
                "exportedAt": "2026-11-30T10:06:00+00:00",
                "contextUsedTokens": 12500,
                "contextSizeTokens": 200000,
                "costAmount": 0.125,
                "costCurrency": "USD"
              },
              "turns": [
                {
                  "role": "user",
                  "text": "Check ~/secrets and fix auth.",
                  "timestamp": "2026-11-30T10:00:00+00:00"
                },
                {
                  "role": "assistant",
                  "text": "## Done\n\nUpdated **Auth.cs** and verified tests.",
                  "timestamp": "2026-11-30T10:01:00+00:00",
                  "toolCalls": [
                    {
                      "toolCallId": "tool-1",
                      "title": "Run tests",
                      "kind": "execute",
                      "status": "completed",
                      "command": "OPENAI_KEY=[REDACTED] curl -H \u0022Authorization: Bearer [REDACTED]\u0022",
                      "exitCode": 0,
                      "outputSummary": "Summary output in ~/code/Octopus/test.log",
                      "fullOutput": "Full line 1\nFull middle secret [REDACTED]\nFull AWS [REDACTED]\nFull line N",
                      "diff": "--- a/Auth.cs\n\u002B\u002B\u002B b/Auth.cs\n@@ -1,2 \u002B1,2 @@\n-old\n\u002Bnew",
                      "primaryPath": "~/code/Octopus/Auth.cs",
                      "addedLines": 1,
                      "removedLines": 1,
                      "files": [
                        "~/code/Octopus/Auth.cs"
                      ]
                    }
                  ]
                }
              ],
              "schemaVersion": 1
            }
            """;
        Assert.Equal(expected, json);

        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("~/code/Octopus", root.GetProperty("metadata").GetProperty("workingDirectory").GetString());

        var tool = root.GetProperty("turns")[1].GetProperty("toolCalls")[0];
        var fullOutput = tool.GetProperty("fullOutput").GetString()!;
        Assert.Contains("Full line 1", fullOutput);
        Assert.Contains("Full line N", fullOutput);
        Assert.DoesNotContain("ghp_1234567890abcdef1234567890", fullOutput);
        Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", fullOutput);
        Assert.Contains("[REDACTED]", fullOutput);
        Assert.True(tool.TryGetProperty("diff", out _));
    }

    [Fact]
    public void Html_export_is_self_contained_with_inline_css_and_zero_external_assets()
    {
        var doc = BuildSampleDocument();
        var html = SessionTranscriptExporter.Export(doc, new SessionExportOptions(
            Format: SessionExportFormat.Html,
            RedactSecrets: true,
            MaskHomeDirectory: true,
            ToolOutputMode: SessionExportToolOutputMode.Full,
            IncludeDiffs: true,
            HomeDirectory: "/Users/alice"));

        Assert.StartsWith("<!DOCTYPE html>", html);
        Assert.Contains("<style>", html);
        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("diff-add", html);
        Assert.Contains("diff-del", html);
        Assert.Contains("exit 0", html);
        Assert.DoesNotContain("sk-proj-abc1234567890abcdef123456", html);
        Assert.DoesNotContain("ghp_1234567890abcdef1234567890", html);
        Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", html);
    }

    [Fact]
    public void Tool_output_and_diff_and_redaction_options_control_exported_content()
    {
        var doc = BuildSampleDocument();

        // ToolOutputMode = None and IncludeDiffs = false
        var minimalMd = SessionTranscriptExporter.Export(doc, new SessionExportOptions(
            Format: SessionExportFormat.Markdown,
            ToolOutputMode: SessionExportToolOutputMode.None,
            IncludeDiffs: false,
            HomeDirectory: "/Users/alice"));

        Assert.Contains("Run tests", minimalMd);
        Assert.Contains("exit 0", minimalMd);
        Assert.DoesNotContain("Summary output", minimalMd);
        Assert.DoesNotContain("Full line 1", minimalMd);
        Assert.DoesNotContain("```diff", minimalMd);

        // RedactSecrets = false and MaskHomeDirectory = false
        var unredactedJson = SessionTranscriptExporter.Export(doc, new SessionExportOptions(
            Format: SessionExportFormat.Json,
            RedactSecrets: false,
            MaskHomeDirectory: false,
            ToolOutputMode: SessionExportToolOutputMode.Full,
            IncludeDiffs: true,
            HomeDirectory: "/Users/alice"));

        Assert.Contains("sk-proj-abc1234567890abcdef123456", unredactedJson);
        Assert.Contains("ghp_1234567890abcdef1234567890", unredactedJson);
        Assert.Contains("AKIAIOSFODNN7EXAMPLE", unredactedJson);
        Assert.Contains("/Users/alice/code/Octopus", unredactedJson);
    }

    [AvaloniaFact]
    public async Task AgentGuiTabViewModel_exports_live_timeline_including_spilled_full_output()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-tab-export-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var bigStdout = "HEAD-TOKEN\n" + new string('m', 36_000) + "\nMIDDLE-MARKER-sk-proj-secret1234567890123456\nTAIL-MARKER";
        fakeFactory.ConfigureNext = session =>
        {
            session.PromptHandler = (s, _, _, _) =>
            {
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "tool-exp",
                    Kind = "execute",
                    Title = "Build project",
                    Command = "dotnet build",
                    Status = "completed",
                    ExitCode = 0,
                    Stdout = bigStdout,
                }));
                s.Emit(new AcpTextDeltaEvent("assistant", "Build succeeded.", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "export-proj");
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();
        var item = opener.OpenAgent("opencode")!;
        var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 720, Content = view };
        window.Show();

        try
        {
            vm.EnsureStarted();
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < deadline && vm.State != AgentGuiState.Ready)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15);
            }
            Assert.Equal(AgentGuiState.Ready, vm.State);

            vm.InputText = "Run build please";
            await vm.SendPromptAsync();

            var pickers = AppHost.Get<FakePickerService>();
            var mdPath = Path.Combine(tempDir, "session.md");
            var htmlPath = Path.Combine(tempDir, "session.html");
            vm.ExportIncludeFullToolOutput = true;
            vm.ExportRedactSecrets = true;

            pickers.SavePath = mdPath;
            await vm.ExportMarkdownCommand.ExecuteAsync(null);
            Assert.True(File.Exists(mdPath));
            var mdContent = await File.ReadAllTextAsync(mdPath);
            Assert.Contains("export-proj", mdContent);
            Assert.Contains("Run build please", mdContent);
            Assert.Contains("Build succeeded.", mdContent);
            Assert.Contains("MIDDLE-MARKER-", mdContent);
            Assert.DoesNotContain("sk-proj-secret1234567890123456", mdContent);

            pickers.SavePath = htmlPath;
            await vm.ExportHtmlCommand.ExecuteAsync(null);
            Assert.True(File.Exists(htmlPath));
            var htmlContent = await File.ReadAllTextAsync(htmlPath);
            Assert.StartsWith("<!DOCTYPE html>", htmlContent);
            Assert.Contains("Build succeeded.", htmlContent);
        }
        finally
        {
            window.Close();
            vm.Dispose();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class TranscriptSessionService : IAgentSessionService
    {
        public AgentSessionGroup? Group { get; set; }
        public SessionTranscript? Transcript { get; set; }
        public bool CanRead(string agentId) => true;
        public Task<IReadOnlyList<AgentSessionAccount>> AccountsAsync(AgentDefinition agent, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentSessionAccount>>([]);
        public Task<AgentSessionGroup> ListAsync(AgentDefinition agent, string projectPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Group ?? new AgentSessionGroup(agent, true, []));
        public Task<SessionTranscript> ReadAsync(AgentSessionInfo session, CancellationToken cancellationToken = default) =>
            Task.FromResult(Transcript ?? new SessionTranscript(session, []));
        public IReadOnlyList<SessionMigrationKind> MigrationKinds(string sourceAgentId, AgentDefinition target) => [];
        public Task<SessionMigrationResult> MigrateAsync(AgentSessionInfo session, SessionMigrationKind kind, SessionMigrationRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Dictionary<string, string>? AccountEnvironment(AgentDefinition agent, string accountDirectory, IReadOnlyDictionary<string, string>? inherited) => null;
    }

    private sealed class NoopMigrationDialog : ISessionMigrationDialog
    {
        public Task<SessionMigrationChoice?> AskAsync(SessionMigrationFormViewModel form) => Task.FromResult<SessionMigrationChoice?>(null);
    }

    [AvaloniaFact, FreshApp]
    public async Task SessionsPanelViewModel_exports_saved_session_to_json_via_row_command()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-panel-export-").FullName;
        try
        {
            var catalog = AppHost.Get<IAgentCatalog>();
            var claude = catalog.Find("claude")!;
            var info = new AgentSessionInfo("claude", "/Users/bob/.claude", "sess-panel-1", "Exportable Session", T0, T0.AddMinutes(10), 2, "claude-opus-4-5", "main", "/Users/bob/.claude/sess-panel-1.jsonl");
            var sessions = new TranscriptSessionService
            {
                Group = new AgentSessionGroup(claude, true, [new AgentSessionAccount("/Users/bob/.claude", "Default", true, [info])]),
                Transcript = new SessionTranscript(info,
                [
                    new SessionTurn(SessionTurnRole.User, "Inspect token ghp_secret1234567890abcdef1234", T0),
                    new SessionTurn(SessionTurnRole.Tool, "git status", T0.AddSeconds(10), "Bash", "On branch main"),
                    new SessionTurn(SessionTurnRole.Assistant, "All clean.", T0.AddSeconds(20)),
                ]),
            };

            var projects = AppHost.Get<IProjectService>();
            projects.AddProject(tempDir, "panel-proj");
            var pickers = AppHost.Get<FakePickerService>();
            var jsonOut = Path.Combine(tempDir, "panel-export.json");
            pickers.SavePath = jsonOut;

            var panel = new SessionsPanelViewModel(
                sessions,
                catalog,
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                projects,
                AppHost.Get<IItemOpener>(),
                new NoopMigrationDialog(),
                AppHost.Get<IDialogService>(),
                AppHost.Get<IAppPaths>(),
                pickers: pickers);

            panel.SetProject(tempDir);
            panel.IsActive = true;
            await panel.LoadAsync();

            panel.Agents[0].OpenCommand.Execute(null);
            var row = Assert.Single(Assert.Single(panel.Groups).Rows);
            Assert.True(row.CanExport);

            await row.ExportJsonCommand.ExecuteAsync(null);
            Assert.True(File.Exists(jsonOut));

            var exported = await File.ReadAllTextAsync(jsonOut);
            Assert.DoesNotContain("ghp_secret1234567890abcdef1234", exported);
            Assert.Contains("Exportable Session", exported);
            Assert.Contains("All clean.", exported);
            Assert.Contains("git status", exported);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
