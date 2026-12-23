using System.Text.Json;
using Microsoft.Data.Sqlite;
using Octopus.Agents.Sessions;

namespace Octopus.Agents.Tests;

public sealed class DevinSessionSourceTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "octopus-devin-sessions-" + Guid.NewGuid().ToString("N"));
    private readonly string _account;
    private readonly string _project;
    private readonly DevinSessionSource _source = new();

    public DevinSessionSourceTests()
    {
        _account = Path.Combine(_home, ".local", "share", "devin", "cli");
        _project = Path.Combine(_home, "code", "Octopus");
        Directory.CreateDirectory(_account);
    }

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    private string DbPath => Path.Combine(_account, "sessions.db");

    private SqliteConnection OpenWrite()
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString();
        var conn = new SqliteConnection(cs);
        conn.Open();
        return conn;
    }

    private void EnsureDb()
    {
        if (File.Exists(DbPath)) return;
        using var conn = OpenWrite();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE sessions (
              id TEXT PRIMARY KEY,
              working_directory TEXT NOT NULL,
              backend_type TEXT NOT NULL,
              model TEXT NOT NULL,
              agent_mode TEXT NOT NULL,
              created_at INTEGER NOT NULL,
              last_activity_at INTEGER NOT NULL,
              title TEXT,
              main_chain_id INTEGER,
              hidden INTEGER NOT NULL DEFAULT 0,
              metadata TEXT
            );
            CREATE TABLE message_nodes (
              row_id INTEGER PRIMARY KEY AUTOINCREMENT,
              session_id TEXT NOT NULL,
              node_id INTEGER NOT NULL,
              parent_node_id INTEGER,
              chat_message TEXT NOT NULL,
              created_at INTEGER NOT NULL,
              metadata TEXT,
              UNIQUE(session_id, node_id)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private void AddSession(string id, string? cwd = null, string? title = null, long created = 1796000000, long updated = 1796000100, long? mainChain = null, int hidden = 0, string model = "swe-2-1-medium")
    {
        EnsureDb();
        using var conn = OpenWrite();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO sessions (id, working_directory, backend_type, model, agent_mode, created_at, last_activity_at, title, main_chain_id, hidden, metadata)
            VALUES ($id, $cwd, 'windsurf', $model, 'normal', $created, $updated, $title, $main, $hidden, '{}');
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$cwd", cwd ?? _project);
        cmd.Parameters.AddWithValue("$model", model);
        cmd.Parameters.AddWithValue("$created", created);
        cmd.Parameters.AddWithValue("$updated", updated);
        cmd.Parameters.AddWithValue("$title", title is null ? DBNull.Value : title);
        cmd.Parameters.AddWithValue("$main", mainChain is { } main ? main : DBNull.Value);
        cmd.Parameters.AddWithValue("$hidden", hidden);
        cmd.ExecuteNonQuery();
    }

    private void AddNode(string session, long node, long? parent, object message, long created = 1796000000, object? nodeMetadata = null)
    {
        EnsureDb();
        using var conn = OpenWrite();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO message_nodes (session_id, node_id, parent_node_id, chat_message, created_at, metadata)
            VALUES ($session, $node, $parent, $message, $created, $metadata);
            """;
        cmd.Parameters.AddWithValue("$session", session);
        cmd.Parameters.AddWithValue("$node", node);
        cmd.Parameters.AddWithValue("$parent", parent is { } p ? p : DBNull.Value);
        cmd.Parameters.AddWithValue("$message", JsonSerializer.Serialize(message));
        cmd.Parameters.AddWithValue("$created", created);
        cmd.Parameters.AddWithValue("$metadata", nodeMetadata is null ? DBNull.Value : JsonSerializer.Serialize(nodeMetadata));
        cmd.ExecuteNonQuery();
    }

    private static object User(string text, bool input = true) => new
    {
        message_id = Guid.NewGuid().ToString(),
        role = "user",
        content = text,
        metadata = new { is_user_input = input, created_at = "2026-11-30T00:00:00Z" },
    };

    private static object Assistant(string? text, string? model = "swe-2-1-medium", object[]? toolCalls = null) => new
    {
        message_id = Guid.NewGuid().ToString(),
        role = "assistant",
        content = text ?? "",
        tool_calls = toolCalls,
        metadata = new { generation_model = model, request_id = Guid.NewGuid().ToString(), created_at = "2026-11-30T00:00:00Z" },
    };

    private static object Tool(string id, string output) => new
    {
        message_id = Guid.NewGuid().ToString(),
        role = "tool",
        tool_call_id = id,
        content = output,
        metadata = new { created_at = "2026-11-30T00:00:00Z" },
    };

    [Fact]
    public async Task Lists_project_sessions_from_the_active_chain_only()
    {
        AddSession("mine", title: "Fix the shell", mainChain: 3, updated: 1796000100);
        AddNode("mine", 0, null, new { role = "system", content = "system" });
        AddNode("mine", 1, 0, User("fix the shell"), 1796000001);
        AddNode("mine", 2, 1, Assistant("Looking."), 1796000002);
        AddNode("mine", 3, 2, Assistant("Done."), 1796000003);
        // A copied branch outside the active chain must not add messages.
        AddNode("mine", 10, null, User("fix the shell"), 1796000004);
        AddNode("mine", 11, 10, Assistant("Copied."), 1796000005);

        AddSession("other", cwd: Path.Combine(_home, "other"), mainChain: 1);
        AddNode("other", 0, null, User("other project"));
        AddNode("other", 1, 0, Assistant("other reply"));
        AddSession("hidden", hidden: 1, mainChain: 1);
        AddNode("hidden", 0, null, User("hidden"));
        AddNode("hidden", 1, 0, Assistant("hidden reply"));

        var sessions = await _source.ListAsync(_account, _project);

        var session = Assert.Single(sessions);
        Assert.Equal("mine", session.SessionId);
        Assert.Equal("devin", session.AgentId);
        Assert.Equal("Fix the shell", session.Title);
        Assert.Equal(3, session.MessageCount);
        Assert.Equal("swe-2-1-medium", session.Model);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796000100), session.UpdatedAt);
    }

    [Fact]
    public async Task Falls_back_to_first_prompt_and_reads_user_assistant_and_tool_turns()
    {
        AddSession("work", mainChain: 4);
        AddNode("work", 0, null, new { role = "system", content = "system" });
        AddNode("work", 1, 0, User("inspect\nthis project"), 1796000001);
        AddNode("work", 2, 1, Assistant("I will inspect it.", toolCalls:
        [
            new { id = "call-1", name = "exec", arguments = new Dictionary<string, object> { ["command"] = "git status\n--short" } },
            new { id = "call-2", name = "edit", arguments = new Dictionary<string, object> { ["file_path"] = "/repo/App.cs", ["old_string"] = "a", ["new_string"] = "b" } },
        ]), 1796000002);
        AddNode("work", 3, 2, Tool("call-1", "M App.cs"), 1796000003);
        AddNode("work", 4, 3, Tool("call-2", "edited"), 1796000004);
        AddNode("work", 5, 4, Assistant("Done."), 1796000005);
        // The leaf was advanced after the final assistant message.
        using (var conn = OpenWrite())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE sessions SET main_chain_id = 5 WHERE id = 'work'";
            cmd.ExecuteNonQuery();
        }

        var session = Assert.Single(await _source.ListAsync(_account, _project));
        Assert.Equal("inspect this project", session.Title);

        var transcript = await _source.ReadAsync(session);

        Assert.Equal(
            [SessionTurnRole.User, SessionTurnRole.Assistant, SessionTurnRole.Tool, SessionTurnRole.Tool, SessionTurnRole.Assistant],
            transcript.Turns.Select(t => t.Role).ToArray());
        Assert.Equal("inspect\nthis project", transcript.Turns[0].Text);
        Assert.Equal("I will inspect it.", transcript.Turns[1].Text);
        Assert.Equal("exec", transcript.Turns[2].ToolName);
        Assert.Equal("git status --short", transcript.Turns[2].Text);
        Assert.Equal("M App.cs", transcript.Turns[2].Output);
        Assert.Equal("edit", transcript.Turns[3].ToolName);
        Assert.Equal("/repo/App.cs", transcript.Turns[3].Text);
        Assert.Equal(["/repo/App.cs"], transcript.Turns[3].Files);
        Assert.Equal("edited", transcript.Turns[3].Output);
        Assert.Equal("Done.", transcript.Turns[4].Text);
    }


    [Fact]
    public async Task Compaction_copies_are_resolved_back_to_the_original_chain()
    {
        AddSession("compact", mainChain: 13);
        AddNode("compact", 0, null, new { role = "system", content = "system" });
        AddNode("compact", 1, 0, User("original prompt"), 1796000001);
        AddNode("compact", 2, 1, Assistant("answer before compaction"), 1796000002);
        // Compaction starts a fresh prefix/summary chain and copies the tail it keeps. The copy points at its source;
        // readers must follow that edge or everything before the compaction disappears (and copied prompts duplicate).
        AddNode("compact", 10, null, new { role = "system", content = "fresh prefix" }, 1796000010);
        AddNode("compact", 11, 10, new { role = "system", content = "summary of the old conversation" }, 1796000011);
        AddNode("compact", 12, 11, Assistant("answer before compaction"), 1796000012,
            nodeMetadata: new { extensions = new Dictionary<string, long[]> { ["compact/prior_node_ids"] = [2] } });
        AddNode("compact", 13, 12, Assistant("answer after compaction"), 1796000013);

        var session = Assert.Single(await _source.ListAsync(_account, _project));
        Assert.Equal("original prompt", session.Title);
        Assert.Equal(3, session.MessageCount);

        var transcript = await _source.ReadAsync(session);

        Assert.Equal(
            [SessionTurnRole.User, SessionTurnRole.Assistant, SessionTurnRole.Assistant],
            transcript.Turns.Select(t => t.Role).ToArray());
        Assert.Equal(["original prompt", "answer before compaction", "answer after compaction"], transcript.Turns.Select(t => t.Text).ToArray());
    }

    [Fact]
    public async Task Missing_database_and_sessions_without_messages_list_nothing()
    {
        Assert.Empty(await _source.ListAsync(_account, _project));
        AddSession("empty", title: "Empty", mainChain: 0);
        Assert.Empty(await _source.ListAsync(_account, _project));
    }

    [Fact]
    public async Task Array_block_assistant_content_extracts_text_summary_and_tool_only_blocks_preserve_previous_summary()
    {
        AddSession("blocks", title: "Block test", mainChain: 3);
        AddNode("blocks", 1, null, User("Check the build"), 1796000001);
        AddNode("blocks", 2, 1, new
        {
            role = "assistant",
            content = new object[]
            {
                new { type = "thinking", text = "hidden thought" },
                new { type = "text", text = "Build succeeded with zero warnings." },
            },
            metadata = new { generation_model = "devin-v2" },
        }, 1796000002);
        // A later assistant node with only tool_use blocks (no text) must NOT overwrite the previous text summary with raw JSON.
        AddNode("blocks", 3, 2, new
        {
            role = "assistant",
            content = new object[]
            {
                new { type = "tool_use", id = "call-9", name = "exec", input = new { cmd = "ls" } },
            },
        }, 1796000003);

        var session = Assert.Single(await _source.ListAsync(_account, _project));
        Assert.Equal("Build succeeded with zero warnings.", session.Summary);
        Assert.Equal("assistant", session.SummaryRole);
        Assert.Equal(_project, session.WorkingDirectory);
    }
}
