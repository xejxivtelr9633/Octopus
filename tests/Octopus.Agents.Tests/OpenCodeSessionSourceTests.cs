using System.Text.Json;
using Microsoft.Data.Sqlite;
using Octopus.Agents.Sessions;

namespace Octopus.Agents.Tests;

public sealed class OpenCodeSessionSourceTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "octopus-opencode-sessions-" + Guid.NewGuid().ToString("N"));
    private readonly string _account;
    private readonly string _project;
    private readonly OpenCodeSessionSource _source = new();

    public OpenCodeSessionSourceTests()
    {
        _account = Path.Combine(_home, ".local", "share", "opencode");
        _project = Path.Combine(_home, "code", "Octopus");
        Directory.CreateDirectory(_account);
    }

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    private string DbPath => Path.Combine(_account, "opencode.db");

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
            CREATE TABLE session (
              id text PRIMARY KEY,
              project_id text NOT NULL,
              parent_id text,
              directory text NOT NULL,
              title text NOT NULL,
              model text,
              time_created integer NOT NULL,
              time_updated integer NOT NULL,
              time_archived integer
            );
            CREATE TABLE message (
              id text PRIMARY KEY,
              session_id text NOT NULL,
              time_created integer NOT NULL,
              data text NOT NULL
            );
            CREATE TABLE part (
              id text PRIMARY KEY,
              message_id text NOT NULL,
              session_id text NOT NULL,
              time_created integer NOT NULL,
              data text NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private void AddSession(string id, string? cwd = null, string title = "", object? model = null, long created = 1796000000000, long updated = 1796000100000, string? parent = null, long? archived = null)
    {
        EnsureDb();
        using var conn = OpenWrite();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO session (id, project_id, parent_id, directory, title, model, time_created, time_updated, time_archived)
            VALUES ($id, 'project', $parent, $cwd, $title, $model, $created, $updated, $archived);
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$parent", parent is null ? DBNull.Value : parent);
        cmd.Parameters.AddWithValue("$cwd", cwd ?? _project);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$model", model is null ? DBNull.Value : JsonSerializer.Serialize(model));
        cmd.Parameters.AddWithValue("$created", created);
        cmd.Parameters.AddWithValue("$updated", updated);
        cmd.Parameters.AddWithValue("$archived", archived is { } a ? a : DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private void AddMessage(string session, string id, object data, long created)
    {
        EnsureDb();
        using var conn = OpenWrite();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO message (id, session_id, time_created, data) VALUES ($id, $session, $created, $data);";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$session", session);
        cmd.Parameters.AddWithValue("$created", created);
        cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(data));
        cmd.ExecuteNonQuery();
    }

    private void AddPart(string session, string message, string id, object data, long created)
    {
        EnsureDb();
        using var conn = OpenWrite();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO part (id, message_id, session_id, time_created, data) VALUES ($id, $message, $session, $created, $data);";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$message", message);
        cmd.Parameters.AddWithValue("$session", session);
        cmd.Parameters.AddWithValue("$created", created);
        cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(data));
        cmd.ExecuteNonQuery();
    }

    private static object UserEnvelope(long created) => new
    {
        role = "user",
        agent = "build",
        model = new { modelID = "unused", providerID = "opencode" },
        time = new { created },
    };

    private static object AssistantEnvelope(long created, string model = "claude-haiku-4-5") => new
    {
        role = "assistant",
        agent = "build",
        modelID = model,
        providerID = "anthropic",
        time = new { created, completed = created + 10 },
    };

    private static object Text(string text) => new { type = "text", text };

    [Fact]
    public async Task Lists_project_sessions_and_skips_children_archived_and_other_projects()
    {
        AddSession("mine", title: "OpenCode work", model: new { id = "session-model", providerID = "opencode" });
        AddMessage("mine", "mu", UserEnvelope(1796000000000), 1796000000000);
        AddPart("mine", "mu", "pu", Text("fix the panel"), 1796000000001);
        AddMessage("mine", "ma", AssistantEnvelope(1796000000010, "claude-sonnet-4-5"), 1796000000010);
        AddPart("mine", "ma", "pa", Text("Done."), 1796000000011);

        AddSession("child", parent: "mine");
        AddMessage("child", "mc", UserEnvelope(1796000000020), 1796000000020);
        AddPart("child", "mc", "pc", Text("child"), 1796000000021);
        AddSession("archived", archived: 1796000000030);
        AddMessage("archived", "mar", UserEnvelope(1796000000030), 1796000000030);
        AddPart("archived", "mar", "par", Text("archived"), 1796000000031);
        AddSession("other", cwd: Path.Combine(_home, "other"));
        AddMessage("other", "mo", UserEnvelope(1796000000040), 1796000000040);
        AddPart("other", "mo", "po", Text("other"), 1796000000041);

        var sessions = await _source.ListAsync(_account, _project);

        var session = Assert.Single(sessions);
        Assert.Equal("mine", session.SessionId);
        Assert.Equal("opencode", session.AgentId);
        Assert.Equal("OpenCode work", session.Title);
        Assert.Equal(2, session.MessageCount);
        Assert.Equal("claude-sonnet-4-5", session.Model);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1796000100000), session.UpdatedAt);
    }

    [Fact]
    public async Task Reads_text_and_tool_parts_in_order()
    {
        var file = Path.Combine(_project, "App.cs");
        AddSession("work");
        AddMessage("work", "mu", UserEnvelope(1796000000000), 1796000000000);
        AddPart("work", "mu", "pu", Text("change\nthe file"), 1796000000001);
        AddMessage("work", "ma1", AssistantEnvelope(1796000000010), 1796000000010);
        AddPart("work", "ma1", "pa1", Text("I will edit it."), 1796000000011);
        AddPart("work", "ma1", "pa2", new
        {
            type = "tool",
            tool = "edit",
            state = new
            {
                input = new { filePath = file, oldString = "a", newString = "b" },
                output = "1 replacement",
                status = "completed",
            },
        }, 1796000000012);
        AddMessage("work", "ma2", AssistantEnvelope(1796000000020), 1796000000020);
        AddPart("work", "ma2", "pa3", Text("Done."), 1796000000021);

        var session = Assert.Single(await _source.ListAsync(_account, _project));
        Assert.Equal("change the file", session.Title);

        var transcript = await _source.ReadAsync(session);

        Assert.Equal(
            [SessionTurnRole.User, SessionTurnRole.Assistant, SessionTurnRole.Tool, SessionTurnRole.Assistant],
            transcript.Turns.Select(t => t.Role).ToArray());
        Assert.Equal("change\nthe file", transcript.Turns[0].Text);
        Assert.Equal("I will edit it.", transcript.Turns[1].Text);
        Assert.Equal("edit", transcript.Turns[2].ToolName);
        Assert.Equal(file, transcript.Turns[2].Text);
        Assert.Equal([file], transcript.Turns[2].Files);
        Assert.Equal("1 replacement", transcript.Turns[2].Output);
        Assert.Equal("Done.", transcript.Turns[3].Text);
    }

    [Fact]
    public async Task Missing_database_and_sessions_without_text_list_nothing()
    {
        Assert.Empty(await _source.ListAsync(_account, _project));
        AddSession("empty", title: "Empty");
        Assert.Empty(await _source.ListAsync(_account, _project));
    }
}
