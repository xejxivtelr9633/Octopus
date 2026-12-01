using System.Text.Json.Nodes;

namespace Octopus.App.Collab.Tools;

/// <summary>MCP tool <c>batch_open</c>: opens an opt-in batch owned by the calling session.</summary>
public sealed class BatchOpenTool : ICollabTool
{
    public string Name => "batch_open";

    public string Description =>
        "Open an opt-in batch owned by you before delegating several tasks. Tasks join it with delegate_task(batch_id=...), and "
        + "batch_seal freezes the membership. With wake_policy 'idle_only' (the only supported policy in this build) your delegates' "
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
                ["enum"] = new JsonArray("all"),
                ["description"] = "'all': settle once every member is sealed and has reached a terminal state.",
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
        if (!BatchToolArgs.TryOptionalString(args, "idempotency_key", out var key, out var keyError))
        {
            return Task.FromResult(CollabToolResult.Error(keyError!));
        }

        return ops.BatchOpenAsync(callerItemId, new CollabBatchOpenRequest
        {
            Title = title,
            JoinPolicy = joinPolicy ?? "all",
            WakePolicy = wakePolicy ?? "idle_only",
            IdempotencyKey = key,
        }, ct);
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
}
