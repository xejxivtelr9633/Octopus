using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents.Sessions;
using Octopus.App.AgentGui;
using Octopus.App.Explorer;
using Octopus.Core.Agents;
using Xunit;

namespace Octopus.App.Tests;

public sealed class TranscriptExportParityTests
{
    [Fact]
    public void Exporter_redacts_secrets_masks_home_and_supports_markdown_json_and_html()
    {
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = "/Users/alice/work/app",
        };
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "u1",
            Kind = AwTimelineItemKind.User,
            Text = "Check /Users/alice/work/app with key sk-proj-1234567890abcdef123456",
        });

        var assistant = new AwTimelineMessageItem
        {
            Id = "a1",
            Kind = AwTimelineItemKind.Assistant,
            MarkdownText = "Updated `Program.cs` successfully.",
        };
        var tool = new AwToolCallStep
        {
            Id = "t1",
            Kind = "edit",
            Title = "Edit Program.cs",
            Status = "completed",
            TerminalOutput = "Bearer supersecrettoken123456",
            DiffFilePath = "Program.cs",
            DiffOriginal = "old()",
            DiffModified = "new()",
        };
        assistant.ToolCalls.Add(tool);
        state.Messages.Add(assistant);

        var doc = AwSessionTranscriptExporter.FromTimeline(
            new SessionExportMetadata("Refactor", WorkingDirectory: "/Users/alice/work/app", AgentId: "claude", AgentName: "Claude Code"),
            state.Messages);

        // 1. Markdown with redaction and diffs enabled
        var md = AwSessionTranscriptExporter.Export(
            doc,
            new SessionExportOptions(
                Format: SessionExportFormat.Markdown,
                RedactSecrets: true,
                MaskHomeDirectory: true,
                ToolOutputMode: SessionExportToolOutputMode.Full,
                IncludeDiffs: true,
                HomeDirectory: "/Users/alice"));

        Assert.DoesNotContain("sk-proj-1234567890abcdef123456", md, StringComparison.Ordinal);
        Assert.DoesNotContain("supersecrettoken123456", md, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", md, StringComparison.Ordinal);
        Assert.Contains("~/work/app", md, StringComparison.Ordinal);
        Assert.Contains("+new()", md, StringComparison.Ordinal);

        // 2. JSON with diffs disabled
        var json = AwSessionTranscriptExporter.Export(
            doc,
            new SessionExportOptions(
                Format: SessionExportFormat.Json,
                RedactSecrets: true,
                MaskHomeDirectory: true,
                ToolOutputMode: SessionExportToolOutputMode.Summary,
                IncludeDiffs: false,
                HomeDirectory: "/Users/alice"));

        using var parsed = JsonDocument.Parse(json);
        Assert.Equal(1, parsed.RootElement.GetProperty("schemaVersion").GetInt32());
        var turns = parsed.RootElement.GetProperty("turns");
        Assert.Equal(2, turns.GetArrayLength());
        var exportedTool = turns[1].GetProperty("toolCalls")[0];
        Assert.False(exportedTool.TryGetProperty("diff", out _));

        // 3. Self-contained HTML
        var html = AwSessionTranscriptExporter.Export(
            doc,
            new SessionExportOptions(
                Format: SessionExportFormat.Html,
                RedactSecrets: true,
                MaskHomeDirectory: true,
                IncludeDiffs: true,
                HomeDirectory: "/Users/alice"));

        Assert.StartsWith("<!DOCTYPE html>", html, StringComparison.Ordinal);
        Assert.Contains("diff-add", html, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-proj-1234567890abcdef123456", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Runtime_exports_live_conversation_honoring_header_options_and_saved_sessions()
    {
        var ct = TestContext.Current.CancellationToken;
        var fakeSessions = new FakeReadSessionService();
        using var host = await LiveRuntimeTestHost.StartAsync(
            ct,
            services => services.Replace(ServiceDescriptor.Singleton<IAgentSessionService>(fakeSessions)));

        var projectDir = await host.AddGitProjectAsync("export-repo", ct);
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = projectDir,
            ExportFormat = "json",
            ExportRedactSecrets = true,
            ExportIncludeDiffs = true,
            ExportIncludeFullToolOutput = true,
        };
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "u1",
            Kind = AwTimelineItemKind.User,
            Text = "Token ghp_abcdefghijklmnopqrstuvwxyz123456",
        });

        var liveJsonPath = Path.Combine(host.Root, "out", "live-export.json");
        var savedLive = await host.Runtime.ExportAgentConversationAsync(state, liveJsonPath, ct);
        Assert.Equal(liveJsonPath, savedLive);
        var liveContent = await File.ReadAllTextAsync(liveJsonPath, ct);
        Assert.DoesNotContain("ghp_abcdefghijklmnopqrstuvwxyz123456", liveContent, StringComparison.Ordinal);
        using (var liveDoc = JsonDocument.Parse(liveContent))
        {
            Assert.Equal("claude", liveDoc.RootElement.GetProperty("metadata").GetProperty("agentId").GetString());
        }

        // Export saved Explorer session as HTML
        var info = new AgentSessionInfo(
            AgentId: "claude",
            AccountDirectory: "/tmp/claude",
            SessionId: "saved-1",
            Title: "Saved Session",
            StartedAt: DateTimeOffset.UtcNow.AddMinutes(-10),
            UpdatedAt: DateTimeOffset.UtcNow,
            MessageCount: 2,
            Model: "claude-sonnet-4-6",
            GitBranch: "main",
            FilePath: "/tmp/claude/saved-1.jsonl");
        var row = new AwSessionItemRow(
            SessionId: "saved-1",
            AgentId: "claude",
            Title: "Saved Session",
            WhenText: "now",
            MetaText: "2 msgs",
            SourceInfo: info,
            WorkspacePath: projectDir);

        var savedHtmlPath = Path.Combine(host.Root, "out", "saved-export.html");
        var savedExplorer = await host.Runtime.ExportExplorerSessionAsync(row, SessionExportFormat.Html, savedHtmlPath, cancellationToken: ct);
        Assert.Equal(savedHtmlPath, savedExplorer);
        var htmlContent = await File.ReadAllTextAsync(savedHtmlPath, ct);
        Assert.StartsWith("<!DOCTYPE html>", htmlContent, StringComparison.Ordinal);
        Assert.Contains("Saved Session", htmlContent, StringComparison.Ordinal);
        Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", htmlContent, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", htmlContent, StringComparison.Ordinal);
    }

    private sealed class FakeReadSessionService : IAgentSessionService
    {
        public bool CanRead(string agentId) => true;

        public Task<IReadOnlyList<AgentSessionAccount>> AccountsAsync(AgentDefinition agent, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentSessionAccount>>([]);

        public Task<AgentSessionGroup> ListAsync(AgentDefinition agent, string projectPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AgentSessionGroup(agent, true, []));

        public Task<SessionTranscript> ReadAsync(AgentSessionInfo session, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SessionTranscript(
                session,
                [
                    new SessionTurn(SessionTurnRole.User, "Deploy with AKIAIOSFODNN7EXAMPLE"),
                    new SessionTurn(SessionTurnRole.Assistant, "Done."),
                ]));

        public IReadOnlyList<SessionMigrationKind> MigrationKinds(string sourceAgentId, AgentDefinition target) => [];

        public Task<SessionMigrationResult> MigrateAsync(
            AgentSessionInfo session,
            SessionMigrationKind kind,
            SessionMigrationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Dictionary<string, string>? AccountEnvironment(
            AgentDefinition agent,
            string accountDirectory,
            IReadOnlyDictionary<string, string>? inherited) => null;
    }
}
