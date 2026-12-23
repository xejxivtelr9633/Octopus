using System.Text.Json;
using Octopus.Acp.Protocol;

namespace Octopus.Acp.Tests;

public sealed class AcpSessionListParserTests
{
    [Fact]
    public void ParseSessionListResult_extracts_top_level_and_meta_fields_without_dropping_metadata()
    {
        const string json = """
        {
          "nextCursor": "page-2",
          "sessions": [
            {
              "sessionId": "01a23b7e-a676-7090-bf07-024c8ad7f855",
              "cwd": "/Users/dev/cit.api",
              "title": "Fix connection pool timeout",
              "updatedAt": "2026-12-03T18:58:00Z",
              "_meta": {
                "lastAssistantMessage": "Updated MaxPoolSize and added retry guard.",
                "messageCount": 36,
                "provider": "copilot",
                "modelId": "claude-sonnet-4",
                "gitBranch": "fix/pool-timeout"
              }
            },
            {
              "id": "sess-unix-meta",
              "_meta": {
                "omp": {
                  "workingDirectory": "/Users/dev/cit.web",
                  "name": "Migrate checkout flow",
                  "summary": "Refactored cart state reducer.",
                  "turn_count": 12,
                  "model": { "provider": "anthropic", "id": "claude-opus-4-5" },
                  "updated_at": 1764788280000
                }
              }
            }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var result = AcpProtocolParser.ParseSessionListResult(doc.RootElement);

        Assert.Equal("page-2", result.NextCursor);
        Assert.Equal(2, result.Sessions.Count);

        var first = result.Sessions[0];
        Assert.Equal("01a23b7e-a676-7090-bf07-024c8ad7f855", first.SessionId);
        Assert.Equal("/Users/dev/cit.api", first.Cwd);
        Assert.Equal("Fix connection pool timeout", first.Title);
        Assert.Equal("Updated MaxPoolSize and added retry guard.", first.Summary);
        Assert.Equal("assistant", first.SummaryRole);
        Assert.Equal(36, first.MessageCount);
        Assert.Equal("copilot/claude-sonnet-4", first.Model);
        Assert.Equal("fix/pool-timeout", first.GitBranch);
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T18:58:00Z"), first.UpdatedAt);

        var second = result.Sessions[1];
        Assert.Equal("sess-unix-meta", second.SessionId);
        Assert.Equal("/Users/dev/cit.web", second.Cwd);
        Assert.Equal("Migrate checkout flow", second.Title);
        Assert.Equal("Refactored cart state reducer.", second.Summary);
        Assert.Equal(12, second.MessageCount);
        Assert.Equal("anthropic/claude-opus-4-5", second.Model);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1764788280000), second.UpdatedAt);
    }

    [Fact]
    public void ParseSessionListResult_handles_minimal_bare_uuid_entries_gracefully()
    {
        const string json = """
        {
          "sessions": [
            {
              "sessionId": "01a23b7e-a676-7090-bf07-024c8ad7f855",
              "updatedAt": "2026-12-03T18:58:00Z"
            }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var result = AcpProtocolParser.ParseSessionListResult(doc.RootElement);

        Assert.Null(result.NextCursor);
        var row = Assert.Single(result.Sessions);
        Assert.Equal("01a23b7e-a676-7090-bf07-024c8ad7f855", row.SessionId);
        Assert.Null(row.Title);
        Assert.Null(row.Summary);
        Assert.Null(row.Model);
        Assert.Null(row.MessageCount);
        Assert.NotNull(row.UpdatedAt);
    }

    [Fact]
    public void ParseSessionListResult_handles_null_or_string_messageCount_ignores_non_session_meta_names_and_parses_float_timestamps()
    {
        const string json = """
        {
          "sessions": [
            {
              "sessionId": "01a23b7e-a676-7090-bf07-024c8ad7f855",
              "messageCount": null,
              "updatedAt": 1764788280.5,
              "_meta": {
                "message_count": "42",
                "lastMessageRole": "user",
                "lastAssistantMessage": "Final assistant reply.",
                "model": { "name": "Claude Sonnet 4", "id": "claude-sonnet-4" },
                "agent": { "name": "omp" },
                "workspace": { "name": "cit.api" },
                "auth": { "provider": "github-oauth" }
              }
            },
            {
              "sessionId": "s-string-nonnumeric",
              "messageCount": "not-a-number",
              "_meta": {
                "turnCount": null,
                "model": "gpt-5"
              }
            }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var result = AcpProtocolParser.ParseSessionListResult(doc.RootElement);

        Assert.Equal(2, result.Sessions.Count);

        var first = result.Sessions[0];
        // _meta.model.name / _meta.agent.name / _meta.workspace.name must NOT be stolen as session Title!
        Assert.Null(first.Title);
        Assert.Equal(42, first.MessageCount);
        Assert.Equal("Final assistant reply.", first.Summary);
        // assistantPreview always sets SummaryRole = "assistant" regardless of lastMessageRole.
        Assert.Equal("assistant", first.SummaryRole);
        // _meta.auth.provider must NOT be combined as model provider.
        Assert.Equal("claude-sonnet-4", first.Model);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1764788280500), first.UpdatedAt);

        var second = result.Sessions[1];
        Assert.Null(second.MessageCount);
        Assert.Equal("gpt-5", second.Model);
    }
}
