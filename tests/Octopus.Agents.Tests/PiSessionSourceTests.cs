using System.Text.Json;
using Octopus.Agents.Sessions;
using Octopus.Agents.Signals;
using Octopus.Core.Agents;

namespace Octopus.Agents.Tests;

public sealed class PiSessionSourceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "octopus-pi-sessions-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectA;
    private readonly string _projectB;
    private readonly PiSessionSource _source = new(PiSessionSource.OmpId);

    public PiSessionSourceTests()
    {
        _projectA = Path.Combine(_root, "code", "cit.api");
        _projectB = Path.Combine(_root, "code", "cit.web");
        Directory.CreateDirectory(_projectA);
        Directory.CreateDirectory(_projectB);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string AccountDir => Path.Combine(_root, ".omp", "agent");

    private string WriteSession(string bucket, string fileName, IEnumerable<string> lines)
    {
        var dir = Path.Combine(AccountDir, "sessions", bucket);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        File.WriteAllLines(path, lines);
        return path;
    }

    private static string J(object? value) => JsonSerializer.Serialize(value);

    [Fact]
    public async Task Lists_omp_sessions_with_title_summary_model_message_count_and_caching()
    {
        var sessionId = "01a23b7e-a676-7090-bf07-024c8ad7f855";
        WriteSession("--code-cit-api--", $"2026-12-03T18-40-00-000Z_{sessionId}.jsonl",
        [
            J(new { type = "session", version = 3, id = sessionId, timestamp = "2026-12-03T18:40:00Z", cwd = _projectA }),
            J(new { type = "model_change", id = "m1", parentId = sessionId, provider = "copilot", modelId = "claude-sonnet-4" }),
            J(new
            {
                type = "message",
                id = "u1",
                parentId = "m1",
                timestamp = "2026-12-03T18:41:00Z",
                message = new
                {
                    role = "user",
                    content = new object[] { new { type = "text", text = "<system-reminder>ctx</system-reminder>帮我排查 cit.api 接口超时问题" } },
                },
            }),
            J(new
            {
                type = "message",
                id = "a1",
                parentId = "u1",
                timestamp = "2026-12-03T18:42:00Z",
                message = new
                {
                    role = "assistant",
                    content = new object[]
                    {
                        new { type = "thinking", thinking = "internal thought" },
                        new { type = "text", text = "正在检查连接池配置。" },
                        new { type = "toolCall", id = "tc-1", name = "read", arguments = new { path = "Program.cs" } },
                    },
                },
            }),
            J(new
            {
                type = "message",
                id = "tr1",
                parentId = "a1",
                timestamp = "2026-12-03T18:42:05Z",
                message = new
                {
                    role = "toolResult",
                    toolCallId = "tc-1",
                    content = new object[] { new { type = "text", text = "MaxPoolSize=10" } },
                },
            }),
            J(new
            {
                type = "message",
                id = "a2",
                parentId = "tr1",
                timestamp = "2026-12-03T18:58:00Z",
                message = new
                {
                    role = "assistant",
                    content = new object[] { new { type = "text", text = "已定位连接池上限过低，已提升至 100 并补充重试。" } },
                },
            }),
        ]);

        var sessions = await _source.ListAsync(AccountDir, _projectA);

        var session = Assert.Single(sessions);
        Assert.Equal("omp", session.AgentId);
        Assert.Equal(sessionId, session.SessionId);
        Assert.Equal("帮我排查 cit.api 接口超时问题", session.Title);
        Assert.Equal("已定位连接池上限过低，已提升至 100 并补充重试。", session.Summary);
        Assert.Equal("assistant", session.SummaryRole);
        Assert.Equal(3, session.MessageCount);
        Assert.Equal("copilot/claude-sonnet-4", session.Model);
        Assert.Equal(_projectA, session.WorkingDirectory);
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T18:58:00Z"), session.UpdatedAt);
        Assert.Equal(1, _source.FullScans);

        // Second listing hits the (Length, LastWriteTimeUtc) cache without reparsing.
        var cached = await _source.ListAsync(AccountDir, _projectA);
        Assert.Single(cached);
        Assert.Equal(1, _source.FullScans);

        // Transcript reading includes user, assistant, and tool turns with tool output attached.
        var transcript = await _source.ReadAsync(session);
        Assert.Equal(4, transcript.Turns.Count);
        Assert.Equal(SessionTurnRole.User, transcript.Turns[0].Role);
        Assert.Equal(SessionTurnRole.Assistant, transcript.Turns[1].Role);
        Assert.Equal(SessionTurnRole.Tool, transcript.Turns[2].Role);
        Assert.Equal("read", transcript.Turns[2].ToolName);
        Assert.Equal("MaxPoolSize=10", transcript.Turns[2].Output);
        Assert.Equal(SessionTurnRole.Assistant, transcript.Turns[3].Role);
    }

    [Fact]
    public async Task Session_info_name_overrides_first_prompt_and_ListAllAsync_returns_all_workspaces()
    {
        WriteSession("--code-cit-api--", "2026-12-03T10-00-00-000Z_aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa.jsonl",
        [
            J(new { type = "session", version = 3, id = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", timestamp = "2026-12-03T10:00:00Z", cwd = _projectA }),
            J(new { type = "message", id = "u1", timestamp = "2026-12-03T10:01:00Z", message = new { role = "user", content = "raw initial prompt" } }),
            J(new { type = "session_info", id = "si1", name = "Renamed API Session" }),
        ]);
        WriteSession("--code-cit-web--", "2026-12-03T12-00-00-000Z_bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb.jsonl",
        [
            J(new { type = "session", version = 3, id = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", timestamp = "2026-12-03T12:00:00Z", cwd = _projectB }),
            J(new { type = "message", id = "u1", timestamp = "2026-12-03T12:01:00Z", message = new { role = "user", content = "Update dashboard table" } }),
        ]);

        var projectOnly = await _source.ListAsync(AccountDir, _projectA);
        var sA = Assert.Single(projectOnly);
        Assert.Equal("Renamed API Session", sA.Title);

        var all = await _source.ListAllAsync(AccountDir);
        Assert.Equal(2, all.Count);
        Assert.Equal("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", all[0].SessionId);
        Assert.Equal(_projectB, all[0].WorkingDirectory);
        Assert.Equal("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", all[1].SessionId);
        Assert.Equal(_projectA, all[1].WorkingDirectory);
    }

    [Fact]
    public async Task AgentSessionService_ListLocalIndexAsync_discovers_omp_sessions_across_extra_directories()
    {
        var extraDir = Path.Combine(_root, "provider-home");
        var sessionsDir = Path.Combine(extraDir, "sessions", "--cit-api--");
        Directory.CreateDirectory(sessionsDir);
        File.WriteAllLines(Path.Combine(sessionsDir, "2026-12-03T15-00-00-000Z_cccccccc-cccc-cccc-cccc-cccccccccccc.jsonl"),
        [
            J(new { type = "session", version = 3, id = "cccccccc-cccc-cccc-cccc-cccccccccccc", timestamp = "2026-12-03T15:00:00Z", cwd = _projectA }),
            J(new { type = "message", id = "u1", timestamp = "2026-12-03T15:01:00Z", message = new { role = "user", content = "Inspect auth middleware" } }),
            J(new { type = "message", id = "a1", timestamp = "2026-12-03T15:02:00Z", message = new { role = "assistant", content = "Reviewed JWT expiry check." } }),
        ]);

        var service = new AgentSessionService(
            new EmptyAccountDiscovery(),
            [new PiSessionSource(PiSessionSource.OmpId)],
            [],
            home: _root);
        var ompDef = new AgentDefinition { Id = "omp", Name = "omp" };

        var indexed = await service.ListLocalIndexAsync(ompDef, projectPaths: [_projectA], extraAccountDirectories: [extraDir]);
        var match = Assert.Single(indexed);
        Assert.Equal("cccccccc-cccc-cccc-cccc-cccccccccccc", match.SessionId);
        Assert.Equal("Inspect auth middleware", match.Title);
        Assert.Equal("Reviewed JWT expiry check.", match.Summary);
    }

    [Fact]
    public async Task Handles_utf8_bom_large_tool_result_skip_and_windows_path_normalization()
    {
        var sessionId = "dddddddd-dddd-dddd-dddd-dddddddddddd";
        var dir = Path.Combine(AccountDir, "sessions", "--bom-test--");
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, $"2026-12-03T16-00-00-000Z_{sessionId}.jsonl");

        var hugeToolResultLine = J(new
        {
            type = "message",
            id = "tr-huge",
            timestamp = "2026-12-03T16:01:30Z",
            message = new
            {
                role = "toolResult",
                toolCallId = "tc-big",
                content = new object[] { new { type = "text", text = new string('Z', 50_000) } },
            },
        });
        Assert.True(PiSessionSource.IsSkippableScanLine(hugeToolResultLine));

        // Write with explicit UTF-8 BOM.
        var lines = new[]
        {
            J(new { type = "session", version = 3, id = sessionId, timestamp = "2026-12-03T16:00:00Z", cwd = _projectA }),
            J(new { type = "message", id = "u1", timestamp = "2026-12-03T16:01:00Z", message = new { role = "user", content = "BOM file prompt" } }),
            hugeToolResultLine,
            J(new { type = "message", id = "a1", timestamp = "2026-12-03T16:02:00Z", message = new { role = "assistant", content = "BOM assistant reply" } }),
        };
        File.WriteAllLines(filePath, lines, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var sessions = await _source.ListAsync(AccountDir, _projectA);
        var found = Assert.Single(sessions);
        Assert.Equal(sessionId, found.SessionId);
        Assert.Equal("BOM file prompt", found.Title);
        Assert.Equal("BOM assistant reply", found.Summary);
        Assert.Equal(2, found.MessageCount);

        // Windows forward-slash / backslash / drive-root normalization checks.
        Assert.True(PiSessionSource.SamePath("C:/Users/Dev/cit.api/", @"c:\Users\Dev\cit.api", isWindowsOverride: true));
        Assert.True(PiSessionSource.SamePath("C:/", @"C:\", isWindowsOverride: true));
        Assert.Equal(@"C:\", PiSessionSource.NormalizePath("C:/", isWindowsOverride: true));
    }

    private sealed class EmptyAccountDiscovery : IAgentAccountDiscovery
    {
        public Task<IReadOnlyList<AgentAccount>> DiscoverAsync(string agentId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentAccount>>([]);
    }
}
