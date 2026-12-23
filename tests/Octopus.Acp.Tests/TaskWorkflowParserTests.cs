using System.Text.Json;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;

namespace Octopus.Acp.Tests;

public sealed class TaskWorkflowParserTests
{
    private readonly AcpDialectRegistry _registry = new();

    [Fact]
    public void TaskCreate_without_input_id_leaves_id_null_and_extracts_id_from_completion_outputs()
    {
        var codebuddy = _registry.Resolve("codebuddy");
        var generic = GenericAcpDialect.Instance;

        // 1. Initial tool_call with OpenAI-compatible toolCallId and CodeBuddy _meta toolName (no taskId in rawInput).
        using var createStartDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-613e14646f874d32b89ee0a81e55eeee",
              "kind": "other",
              "status": "in_progress",
              "_meta": { "codebuddy.ai/toolName": "TaskCreate" },
              "rawInput": {
                "subject": "创建 config.json 配置文件",
                "description": "Write config.json with default shelf parameters"
              }
            }
            """);
        var start = AcpProtocolParser.ParseToolCallUpdate(createStartDoc.RootElement, codebuddy);
        Assert.Equal("TaskCreate", start.Name);
        Assert.Equal("task_create", start.WorkflowAction);
        var startEntry = Assert.Single(start.WorkflowTasks);
        Assert.Null(startEntry.Id);
        Assert.Equal("创建 config.json 配置文件", startEntry.Content);
        Assert.Equal("pending", startEntry.Status);

        // 2. Completion tool_call_update without rawInput or name (relies on inheritedName + text output).
        using var createDoneTextDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-613e14646f874d32b89ee0a81e55eeee",
              "status": "completed",
              "content": [
                {
                  "type": "content",
                  "content": {
                    "type": "text",
                    "text": "Task #1 created successfully: 创建 config.json 配置文件"
                  }
                }
              ]
            }
            """);
        var doneText = AcpProtocolParser.ParseToolCallUpdate(createDoneTextDoc.RootElement, codebuddy, inheritedName: start.Name);
        Assert.Equal("task_create", doneText.WorkflowAction);
        var doneTextEntry = Assert.Single(doneText.WorkflowTasks);
        Assert.Equal("1", doneTextEntry.Id);
        Assert.Equal("创建 config.json 配置文件", doneTextEntry.Content);
        Assert.Equal("", doneTextEntry.Status);

        // 3. Nested JSON object { "task": { "id": "4", "subject": "..." } } in rawOutput.
        using var nestedJsonDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-13292146fb504f9bb8b35828afb03cd8",
              "title": "TaskCreate",
              "status": "completed",
              "rawOutput": {
                "task": { "id": "4", "subject": "创建配置模型和货架服务" }
              }
            }
            """);
        var nestedJson = AcpProtocolParser.ParseToolCallUpdate(nestedJsonDoc.RootElement, generic);
        Assert.Equal("task_create", nestedJson.WorkflowAction);
        var nestedEntry = Assert.Single(nestedJson.WorkflowTasks);
        Assert.Equal("4", nestedEntry.Id);
        Assert.Equal("创建配置模型和货架服务", nestedEntry.Content);

        // 4. Flat JSON object with numeric id { "id": 5 } in rawOutput.
        using var numericOutDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-52f0aa2d3ffc43e29cfe35a143b4a948",
              "name": "TaskCreate",
              "status": "completed",
              "rawOutput": { "id": 5 }
            }
            """);
        var numericOut = AcpProtocolParser.ParseToolCallUpdate(numericOutDoc.RootElement, generic);
        Assert.Equal("5", Assert.Single(numericOut.WorkflowTasks).Id);

        // 5. JSON string embedded inside text content.
        using var jsonTextDoc = JsonDocument.Parse("""
            {
              "toolCallId": "call_abc123",
              "status": "completed",
              "content": [
                {
                  "type": "content",
                  "content": { "type": "text", "text": "{\"taskId\": 6}" }
                }
              ]
            }
            """);
        var jsonText = AcpProtocolParser.ParseToolCallUpdate(jsonTextDoc.RootElement, generic, inheritedName: "TaskCreate");
        Assert.Equal("6", Assert.Single(jsonText.WorkflowTasks).Id);

        // 6. Subject mentioning an issue number (#244) must not override the created task ID (#7).
        using var issueRefDoc = JsonDocument.Parse("""
            {
              "toolCallId": "call_issue_244",
              "name": "TaskCreate",
              "status": "completed",
              "rawOutput": { "text": "Task #7 created successfully: Fix #244 blank task list" }
            }
            """);
        var issueRef = AcpProtocolParser.ParseToolCallUpdate(issueRefDoc.RootElement, codebuddy);
        Assert.Equal("7", Assert.Single(issueRef.WorkflowTasks).Id);

        // 7. Failed TaskCreate must not extract a task ID from error text.
        using var failedDoc = JsonDocument.Parse("""
            {
              "toolCallId": "call_fail_1",
              "name": "TaskCreate",
              "status": "failed",
              "rawOutput": { "text": "Error: Task #99 created failed" }
            }
            """);
        var failed = AcpProtocolParser.ParseToolCallUpdate(failedDoc.RootElement, generic);
        Assert.Empty(failed.WorkflowTasks);

        // 8. Output without any task ID leaves Id null when rawInput has subject.
        using var noIdDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-00000000000000000000000000000001",
              "name": "TaskCreate",
              "status": "completed",
              "rawInput": { "subject": "Run verification" },
              "rawOutput": { "text": "OK" }
            }
            """);
        var noId = AcpProtocolParser.ParseToolCallUpdate(noIdDoc.RootElement, generic);
        var noIdEntry = Assert.Single(noId.WorkflowTasks);
        Assert.Null(noIdEntry.Id);
        Assert.Equal("Run verification", noIdEntry.Content);
    }

    [Fact]
    public void TaskUpdate_parses_string_numeric_and_hash_prefixed_ids_and_normalizes_status()
    {
        var codebuddy = _registry.Resolve("codebuddy");

        using var strIdDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-upd-1",
              "_meta": { "codebuddy.ai/toolName": "TaskUpdate" },
              "status": "completed",
              "rawInput": { "taskId": "1", "status": "completed" }
            }
            """);
        var strUpd = AcpProtocolParser.ParseToolCallUpdate(strIdDoc.RootElement, codebuddy);
        Assert.Equal("task_update", strUpd.WorkflowAction);
        var e1 = Assert.Single(strUpd.WorkflowTasks);
        Assert.Equal("1", e1.Id);
        Assert.Equal("completed", e1.Status);
        Assert.Equal("", e1.Content);

        using var numIdDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-upd-2",
              "name": "TaskUpdate",
              "status": "completed",
              "rawInput": { "taskId": 2, "status": "in-progress", "activeForm": "Implementing logic" }
            }
            """);
        var numUpd = AcpProtocolParser.ParseToolCallUpdate(numIdDoc.RootElement, codebuddy);
        var e2 = Assert.Single(numUpd.WorkflowTasks);
        Assert.Equal("2", e2.Id);
        Assert.Equal("in_progress", e2.Status);
        Assert.Equal("Implementing logic", e2.ActiveForm);

        using var hashIdDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-upd-3",
              "name": "TaskUpdate",
              "status": "completed",
              "rawInput": { "task_id": "#3", "status": "done" }
            }
            """);
        var hashUpd = AcpProtocolParser.ParseToolCallUpdate(hashIdDoc.RootElement, codebuddy);
        var e3 = Assert.Single(hashUpd.WorkflowTasks);
        Assert.Equal("3", e3.Id);
        Assert.Equal("completed", e3.Status);

        using var deleteDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-upd-4",
              "name": "TaskUpdate",
              "status": "completed",
              "rawInput": { "id": 4, "status": "deleted" }
            }
            """);
        var delUpd = AcpProtocolParser.ParseToolCallUpdate(deleteDoc.RootElement, codebuddy);
        var e4 = Assert.Single(delUpd.WorkflowTasks);
        Assert.Equal("4", e4.Id);
        Assert.Equal("deleted", e4.Status);

        using var emptyInputDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-upd-5",
              "name": "TaskUpdate",
              "status": "in_progress",
              "rawInput": {}
            }
            """);
        var emptyUpd = AcpProtocolParser.ParseToolCallUpdate(emptyInputDoc.RootElement, codebuddy);
        Assert.Equal("task_update", emptyUpd.WorkflowAction);
        Assert.Empty(emptyUpd.WorkflowTasks);
    }

    [Fact]
    public void TodoWrite_and_ParsePlanEntries_handle_numeric_ids_and_skip_blank_entries()
    {
        var generic = GenericAcpDialect.Instance;
        using var todoDoc = JsonDocument.Parse("""
            {
              "toolCallId": "todo_1",
              "name": "TodoWrite",
              "status": "completed",
              "rawInput": {
                "todos": [
                  { "id": "1", "content": "Inspect parser", "status": "completed" },
                  { "id": 2, "content": "Fix reconciliation", "status": "in_progress", "blockedBy": [1] },
                  { "id": 3, "content": "   ", "status": "pending" }
                ]
              }
            }
            """);
        var todo = AcpProtocolParser.ParseToolCallUpdate(todoDoc.RootElement, generic);
        Assert.Equal("todo_write", todo.WorkflowAction);
        Assert.Equal(2, todo.WorkflowTasks.Count);
        Assert.Equal("1", todo.WorkflowTasks[0].Id);
        Assert.Equal("completed", todo.WorkflowTasks[0].Status);
        Assert.Equal("2", todo.WorkflowTasks[1].Id);
        Assert.Equal("in_progress", todo.WorkflowTasks[1].Status);
        Assert.Equal(["1"], todo.WorkflowTasks[1].BlockedBy);
    }
}
