using System.Text.Json.Nodes;

namespace Octopus.App.Collab.Tools;

/// <summary>MCP tool <c>await_events</c> of the collaboration bus: its contract (name, description, schema, arguments).</summary>
public sealed class AwaitEventsTool : ICollabTool
{
    public string Name => "await_events";

    public string Description =>
        "Wait briefly (up to 45s) for delegated tasks or negotiation threads to report updates or finish. Each change is reported once: finished items you have already seen are omitted unless you name them in ids. Returns immediately when there is news or when nothing is pending, otherwise returns live progress on timeout. A task carries 'delivery_id' (the creation turn), 'result_delivery_id' (the latest report), 'outcome', 'exit_reason', 'structured_result', and exact 'artifacts'/'modified_files'. A running task is pending until it reports a new unanswered result or finishes. With 'after_seq', returns immediately instead with the durable events owned by this session after that cursor (each with a stable event_id, seq and payload) and the next cursor; this read never consumes the task/thread view or pending wakeups. That cursor is scoped to the exact ids filter shape used to obtain it and must not be reused with a different ids shape. The durable inbox is bounded and global, not per-owner: a restart read from 0 recovers only retained events. Sequence gaps are expected because sequence numbers are also used outside the inbox, so a gap does not prove whether a particular old inbox event was pruned.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["ids"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Optional list of task_id and/or thread_id values to watch (empty watches all active items for caller).",
            },
            ["timeout_seconds"] = new JsonObject { ["type"] = "integer", ["description"] = "Seconds to wait before returning current progress (1-45, default 25)." },
            ["after_seq"] = new JsonObject
            {
                ["type"] = "integer",
                ["minimum"] = 0,
                ["description"] = "Optional durable inbox cursor. Returns events owned by this session with seq greater than this value, plus the next cursor. "
                    + "When ids is also given, only events for those task/thread ids are returned; ids owned by another session are reported in unknown_ids. "
                    + "The cursor is scoped to the exact ids filter shape used to obtain it and must not be reused with a different ids shape. "
                    + "A fresh session can pass 0 after a restart to recover reports recorded before the restart, but the inbox is bounded and global, "
                    + "not per-owner, so only retained events can be recovered. Sequence gaps are expected because sequence numbers are also used outside "
                    + "the inbox; a gap does not prove whether a particular old inbox event was pruned. A store written by a newer app version "
                    + "or that could not be safely read returns an explicit error instead of looking like an empty inbox.",
            },
        },
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        if (!args.TryOptionalNonNegativeLong("after_seq", out var afterSeq, out var afterSeqError))
        {
            return Task.FromResult(CollabToolResult.Error(afterSeqError!));
        }

        IReadOnlyCollection<string> ids;
        if (afterSeq is not null && args.HasKey("ids"))
        {
            if (!args.TryExactStringList("ids", out var exactIds, out var idsError))
            {
                return Task.FromResult(CollabToolResult.Error(idsError!));
            }
            ids = exactIds.Select(static s => s.Trim()).ToList();
        }
        else
        {
            ids = args.StringList("ids");
        }

        return ops.AwaitEventsAsync(callerItemId, ids, Math.Clamp(args.Int("timeout_seconds") ?? 25, 1, 45), ct, afterSeq);
    }
}
