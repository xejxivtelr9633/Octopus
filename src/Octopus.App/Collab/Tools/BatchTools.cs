using System.Text.Json.Nodes;

namespace Octopus.App.Collab.Tools;

/// <summary>MCP tool <c>batch_open</c>: opens an opt-in batch owned by the calling session.</summary>
public sealed class BatchOpenTool : ICollabTool
{
    public string Name => "batch_open";

    public string Description =>
        "Open an opt-in batch owned by you before delegating several tasks. Tasks join it with delegate_task(batch_id=...), and "
        + "batch_seal freezes the membership. Join policies: 'all' settles when every member is terminal; 'any' settles on the first "
        + "valid explicit report; 'milestone' settles at a configured count, ratio, member or stage; 'manual' never wakes you itself, "
        + "and batch_resume collects it. With wake_policy 'idle_only' (the only supported policy in this build) your delegates' "
        + "explicit reports are recorded without waking you while the batch is open or below its threshold; when it settles you get "
        + "exactly one aggregate wake, queued until your current turn ends. This batch only affects its own members; legacy "
        + "delegate_task calls keep their behavior.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Short human-readable batch title shown in the settlement wake." },
            ["join_policy"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("all", "any", "milestone", "manual"),
                ["description"] = "'all': settle once every member reaches a terminal state. 'any': settle on the first explicit report. "
                    + "'milestone': settle when any configured count, ratio, named member or stage criterion is reached. "
                    + "'manual': stay silent until batch_resume.",
            },
            ["milestone_count"] = new JsonObject
            {
                ["type"] = "integer",
                ["description"] = "Milestone alternative: settle after this many members explicitly report or complete. Requires join_policy 'milestone'.",
            },
            ["milestone_ratio"] = new JsonObject
            {
                ["type"] = "number",
                ["description"] = "Milestone alternative: settle after this ratio of sealed members report or complete, rounded up. Requires join_policy 'milestone'.",
            },
            ["milestone_tasks"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Milestone alternative: task or session ids whose report or completion settles the batch. Requires join_policy 'milestone'.",
            },
            ["milestone_stage"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Milestone alternative: settle when a member delegated with this stage reports or completes. Requires join_policy 'milestone'.",
            },
            ["wake_policy"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("idle_only"),
                ["description"] = "'idle_only': one aggregate wake at settlement instead of per-report wakes. "
                    + "'immediate' and 'none' are reserved for a later branch and are rejected in this build.",
            },
            ["idempotency_key"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional stable key for this open. The batch is durably saved before it is acknowledged; "
                    + "retrying the same key from the same session returns the original batch_id with deduplicated: true.",
            },
        },
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        if (!BatchToolArgs.TryOptionalString(args, "title", out var title, out var titleError))
        {
            return Task.FromResult(CollabToolResult.Error(titleError!));
        }
        if (!BatchToolArgs.TryOptionalString(args, "join_policy", out var joinPolicy, out var joinError))
        {
            return Task.FromResult(CollabToolResult.Error(joinError!));
        }
        if (!BatchToolArgs.TryOptionalString(args, "wake_policy", out var wakePolicy, out var wakeError))
        {
            return Task.FromResult(CollabToolResult.Error(wakeError!));
        }
        if (!BatchToolArgs.TryOptionalInt(args, "milestone_count", out var milestoneCount, out var milestoneCountError))
        {
            return Task.FromResult(CollabToolResult.Error(milestoneCountError!));
        }
        if (!BatchToolArgs.TryOptionalNumber(args, "milestone_ratio", out var milestoneRatio, out var milestoneRatioError))
        {
            return Task.FromResult(CollabToolResult.Error(milestoneRatioError!));
        }
        if (!BatchToolArgs.TryOptionalStringList(args, "milestone_tasks", out var milestoneTasks, out var milestoneTasksError))
        {
            return Task.FromResult(CollabToolResult.Error(milestoneTasksError!));
        }
        if (!BatchToolArgs.TryOptionalString(args, "milestone_stage", out var milestoneStage, out var milestoneStageError))
        {
            return Task.FromResult(CollabToolResult.Error(milestoneStageError!));
        }
        if (!BatchToolArgs.TryOptionalString(args, "idempotency_key", out var key, out var keyError))
        {
            return Task.FromResult(CollabToolResult.Error(keyError!));
        }

        return ops.BatchOpenAsync(callerItemId, new CollabBatchOpenRequest
        {
            Title = title,
            JoinPolicy = joinPolicy ?? "all",
            WakePolicy = wakePolicy ?? "idle_only",
            MilestoneCount = milestoneCount,
            MilestoneRatio = milestoneRatio,
            MilestoneTasks = milestoneTasks,
            MilestoneStage = milestoneStage,
            IdempotencyKey = key,
        }, ct);
    }
}

/// <summary>MCP tool <c>batch_resume</c>: collects a manual batch, or resumes one paused for human action.</summary>
public sealed class BatchResumeTool : ICollabTool
{
    public string Name => "batch_resume";

    public string Description =>
        "Collect a sealed batch you own that is waiting for a human ('manual'), or resume one paused by an exceptional rule. "
        + "A manual batch never wakes you on its own reports, failures, aborts or cancellations; this call sends its single "
        + "aggregate wake with the results collected so far. Resuming an already settled manual batch returns the original result "
        + "with deduplicated: true and never sends a second wake; batches that settle automatically refuse this call unless currently paused.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray("batch_id"),
        ["properties"] = new JsonObject
        {
            ["batch_id"] = new JsonObject { ["type"] = "string", ["description"] = "The batch id returned by batch_open." },
            ["note"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional note included in the aggregate wake, for example what the human decided.",
            },
        },
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        var batchId = args.PresentString("batch_id", out _, out var batchIdMalformed);
        if (batchIdMalformed)
        {
            return Task.FromResult(CollabToolResult.Error("'batch_id' must be a string when present."));
        }
        if (!BatchToolArgs.TryOptionalString(args, "note", out var note, out var noteError))
        {
            return Task.FromResult(CollabToolResult.Error(noteError!));
        }
        return ops.BatchResumeAsync(callerItemId, batchId ?? "", note, ct);
    }
}

/// <summary>MCP tool <c>batch_seal</c>: freezes an open batch and reports whether it settled.</summary>
public sealed class BatchSealTool : ICollabTool
{
    public string Name => "batch_seal";

    public string Description =>
        "Freeze an open batch you own and persist the sealed state before returning. Membership cannot change after this call. "
        + "If the join policy is already met, the batch settles at seal time and its one wake is delivered or queued for the "
        + "owner's idle turn; otherwise it settles when the last member reports. Repeating a seal with the same idempotency_key "
        + "returns the latest counts with deduplicated: true and never sends a second wake. A keyless seal on an already sealed "
        + "batch retries a settlement that could not be saved.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray("batch_id"),
        ["properties"] = new JsonObject
        {
            ["batch_id"] = new JsonObject { ["type"] = "string", ["description"] = "The batch id returned by batch_open." },
            ["expected_count"] = new JsonObject
            {
                ["type"] = "integer",
                ["description"] = "Optional guard: seal only if the batch has exactly this many members.",
            },
            ["idempotency_key"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional stable key for this seal. Repeating it returns the latest counts with "
                    + "deduplicated: true and never sends a second wake.",
            },
        },
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        var batchId = args.PresentString("batch_id", out _, out var batchIdMalformed);
        if (batchIdMalformed)
        {
            return Task.FromResult(CollabToolResult.Error("'batch_id' must be a string when present."));
        }
        if (!BatchToolArgs.TryOptionalString(args, "idempotency_key", out var key, out var keyError))
        {
            return Task.FromResult(CollabToolResult.Error(keyError!));
        }
        var expectedCount = args.Int("expected_count");
        if (args.Has("expected_count") && !args.IsNull("expected_count") && expectedCount is null)
        {
            return Task.FromResult(CollabToolResult.Error("'expected_count' must be an integer when present."));
        }
        return ops.BatchSealAsync(callerItemId, batchId ?? "", expectedCount, key, ct);
    }
}

internal static class BatchToolArgs
{
    public static bool TryOptionalString(CollabToolArgs args, string key, out string? value, out string? error)
    {
        if (args.IsNull(key))
        {
            value = null;
            error = null;
            return true;
        }
        value = args.PresentString(key, out _, out var malformed);
        error = malformed ? $"'{key}' must be a string when present." : null;
        return !malformed;
    }

    public static bool TryOptionalInt(CollabToolArgs args, string key, out int? value, out string? error)
    {
        value = null;
        error = null;
        if (!args.HasKey(key) || args.IsNull(key)) return true;
        value = args.Int(key);
        if (value is not null) return true;
        error = $"'{key}' must be an integer when present.";
        return false;
    }

    public static bool TryOptionalNumber(CollabToolArgs args, string key, out double? value, out string? error)
    {
        value = null;
        error = null;
        if (!args.HasKey(key) || args.IsNull(key)) return true;
        value = args.Number(key);
        if (value is not null) return true;
        error = $"'{key}' must be a number when present.";
        return false;
    }

    public static bool TryOptionalStringList(CollabToolArgs args, string key, out IReadOnlyList<string> values, out string? error)
    {
        if (args.IsNull(key))
        {
            values = [];
            error = null;
            return true;
        }
        return args.TryExactStringList(key, out values, out error);
    }
}
