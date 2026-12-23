using System.Text.Json.Nodes;
using Octopus.App.Bots.Remote;
using Octopus.Core.Bots;

namespace Octopus.App.Bots;

public sealed partial class BotScheduleMcpServer
{
    private async Task<JsonObject> DiscoverRemoteBotsAsync(BotDefinition callerBot, CancellationToken ct)
    {
        var service = _crossHostDelegation?.Invoke();
        if (service is null)
        {
            return Error("Cross-host Bot delegation is unavailable on this host.");
        }

        var items = await service.DiscoverAsync(callerBot.Id, ct).ConfigureAwait(false);
        var array = new JsonArray();
        foreach (var item in items)
        {
            var status = item.Status switch
            {
                RemoteBotDiscoveryStatus.Authorized => "authorized",
                RemoteBotDiscoveryStatus.Unauthorized => "unauthorized",
                RemoteBotDiscoveryStatus.HostOffline => "host_offline",
                RemoteBotDiscoveryStatus.Unsupported => "unsupported",
                _ => "unsupported",
            };
            var obj = new JsonObject
            {
                ["host_id"] = item.HostId,
                ["host_name"] = item.HostName,
                ["is_cloud"] = item.IsCloud,
                ["status"] = status,
            };
            if (item.BotId is not null) obj["bot_id"] = item.BotId;
            if (item.BotName is not null) obj["bot_name"] = item.BotName;
            if (item.AgentId is not null) obj["agent_id"] = item.AgentId;
            if (item.Reason is not null) obj["reason"] = item.Reason;
            array.Add((JsonNode)obj);
        }

        var payload = new JsonObject { ["items"] = array };
        return Text(payload.ToJsonString());
    }

    private async Task<JsonObject> DelegateRemoteBotAsync(BotDefinition callerBot, string callerChatId, JsonObject? args, CancellationToken ct)
    {
        var service = _crossHostDelegation?.Invoke();
        if (service is null)
        {
            return Error("Cross-host Bot delegation is unavailable on this host.");
        }

        var targetHost = Str(args, "target_host")?.Trim();
        var targetBot = Str(args, "target_bot")?.Trim();
        var prompt = Str(args, "prompt")?.Trim();
        var rawScope = Str(args, "scope");
        var scopeDescription = Str(args, "scope_description")?.Trim();
        var title = Str(args, "title")?.Trim();

        if (string.IsNullOrWhiteSpace(targetHost)) return Error("target_host is required.");
        if (string.IsNullOrWhiteSpace(targetBot)) return Error("target_bot is required.");
        if (string.IsNullOrWhiteSpace(prompt)) return Error("prompt is required.");
        if (!CrossHostBotDelegationService.TryParseScope(rawScope, out var scope))
        {
            return Error("scope must be one of: read_only, workspace, custom.");
        }

        var result = await service.DelegateAsync(
            new CrossHostBotDelegationRequest(
                SourceBotId: callerBot.Id,
                SourceBotName: callerBot.Name,
                SourceChatId: callerChatId,
                TargetHostId: targetHost,
                TargetBotId: targetBot,
                Prompt: prompt,
                Scope: scope,
                ScopeDescription: scopeDescription,
                Title: title),
            ct).ConfigureAwait(false);

        if (!result.Accepted || result.Task is null)
        {
            var errPayload = new JsonObject
            {
                ["error"] = result.ErrorCode ?? "failed",
                ["message"] = result.ErrorMessage ?? "Delegation failed.",
            };
            if (result.Task is not null)
            {
                errPayload["task_id"] = result.Task.TaskId;
                errPayload["status"] = result.Task.Status.ToString().ToLowerInvariant();
            }

            return Error(errPayload.ToJsonString());
        }

        var okPayload = SerializeDelegationTask(result.Task);
        okPayload["message"] = $"Delegated task {result.Task.TaskId} to '{result.Task.TargetBotName}' on '{result.Task.TargetHostName}'. Results will be redacted and automatically returned to this chat.";
        return Text(okPayload.ToJsonString());
    }

    private JsonObject GetRemoteDelegationStatus(BotDefinition callerBot, JsonObject? args)
    {
        var service = _crossHostDelegation?.Invoke();
        if (service is null)
        {
            return Error("Cross-host Bot delegation is unavailable on this host.");
        }

        var taskId = Str(args, "task_id")?.Trim();
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            var task = service.GetTask(taskId);
            if (task is null)
            {
                return Error($"Delegation task '{taskId}' not found.");
            }

            return Text(SerializeDelegationTask(task).ToJsonString());
        }

        var limit = Int(args, "limit") ?? 20;
        var tasks = service.ListTasks(callerBot.Id, limit);
        var array = new JsonArray();
        foreach (var task in tasks)
        {
            array.Add((JsonNode)SerializeDelegationTask(task));
        }

        var payload = new JsonObject { ["tasks"] = array };
        return Text(payload.ToJsonString());
    }

    private async Task<JsonObject> CancelRemoteDelegationAsync(JsonObject? args, CancellationToken ct)
    {
        var service = _crossHostDelegation?.Invoke();
        if (service is null)
        {
            return Error("Cross-host Bot delegation is unavailable on this host.");
        }

        var taskId = Str(args, "task_id")?.Trim();
        if (string.IsNullOrWhiteSpace(taskId)) return Error("task_id is required.");

        var canceled = await service.CancelTaskAsync(taskId, ct).ConfigureAwait(false);
        var task = service.GetTask(taskId);
        if (!canceled)
        {
            return Error($"Delegation task '{taskId}' could not be canceled (not found or already finished).");
        }

        var payload = new JsonObject
        {
            ["task_id"] = taskId,
            ["canceled"] = true,
            ["status"] = task is null ? "canceled" : task.Status.ToString().ToLowerInvariant(),
        };
        return Text(payload.ToJsonString());
    }

    private static JsonObject SerializeDelegationTask(BotDelegationTask task)
    {
        var obj = new JsonObject
        {
            ["task_id"] = task.TaskId,
            ["source_host_id"] = task.SourceHostId,
            ["source_bot_id"] = task.SourceBotId,
            ["source_bot_name"] = task.SourceBotName,
            ["source_chat_id"] = task.SourceChatId,
            ["target_host_id"] = task.TargetHostId,
            ["target_host_name"] = task.TargetHostName,
            ["target_bot_id"] = task.TargetBotId,
            ["target_bot_name"] = task.TargetBotName,
            ["scope"] = CrossHostBotDelegationService.FormatScopeName(task.Scope),
            ["status"] = task.Status.ToString().ToLowerInvariant(),
            ["created_at"] = task.CreatedAt.ToString("O"),
            ["auto_return_delivered"] = task.AutoReturnDelivered,
        };
        if (task.TargetChatId is not null) obj["target_chat_id"] = task.TargetChatId;
        if (task.Title is not null) obj["title"] = task.Title;
        if (task.StartedAt is { } startedAt) obj["started_at"] = startedAt.ToString("O");
        if (task.CompletedAt is { } completedAt) obj["completed_at"] = completedAt.ToString("O");
        if (task.RedactedReport is not null) obj["redacted_report"] = task.RedactedReport;
        if (task.Error is not null) obj["error"] = task.Error;
        if (task.GrantId is not null) obj["grant_id"] = task.GrantId;
        return obj;
    }

    private static JsonObject[] BuildCrossHostDelegationToolSchemas() =>
    [
        Tool(
            "bot_discover_remote",
            "Discover paired remote and Octopus Cloud hosts and their Bots, reporting each entry as authorized, unauthorized, host_offline, or unsupported.",
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }),
        Tool(
            "bot_delegate_remote",
            "Delegate a text task to an explicitly authorized Bot on a paired remote or Octopus Cloud host. Returns task_id immediately while executing under the target host's local approval policy and automatically returning the redacted report to this chat.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["target_host"] = new JsonObject { ["type"] = "string", ["description"] = "Paired remote or Cloud host id or name from bot_discover_remote." },
                    ["target_bot"] = new JsonObject { ["type"] = "string", ["description"] = "Target Bot id or name on that host." },
                    ["prompt"] = new JsonObject { ["type"] = "string", ["description"] = "Task instructions to delegate." },
                    ["scope"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("read_only", "workspace", "custom"),
                        ["description"] = "Requested scope (default: read_only). Must be permitted by an active owner grant.",
                    },
                    ["scope_description"] = new JsonObject { ["type"] = "string", ["description"] = "Optional description when scope is custom." },
                    ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Optional title for the dedicated chat inside the target Bot's workspace." },
                },
                ["required"] = new JsonArray("target_host", "target_bot", "prompt"),
            }),
        Tool(
            "bot_delegation_status",
            "Query the status and redacted report of a cross-host delegated task by task_id, or list recent delegated tasks for this Bot.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["task_id"] = new JsonObject { ["type"] = "string", ["description"] = "Optional task_id returned by bot_delegate_remote." },
                    ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "Max recent tasks to list when task_id is omitted (default: 20)." },
                },
            }),
        Tool(
            "bot_delegation_cancel",
            "Cancel an in-flight cross-host delegated task by task_id.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["task_id"] = new JsonObject { ["type"] = "string", ["description"] = "task_id to cancel." },
                },
                ["required"] = new JsonArray("task_id"),
            }),
    ];
}
