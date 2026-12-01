using System.Text.Json.Nodes;

namespace Octopus.App.Collab.Tools;

/// <summary>MCP tool <c>reply_thread</c> of the collaboration bus: its contract (name, description, schema, arguments).</summary>
public sealed class ReplyThreadTool : ICollabTool
{
    public string Name => "reply_thread";

    public string Description =>
        "Reply explicitly to an active cross-session collaboration thread. Records the reply ('recorded': true) and reports wakeup delivery separately in 'delivery' "
        + "('delivered', 'delivered_via_await', 'awaiting_mirror', 'failed', 'ambiguous', 'batched_pending_seal', 'queued_for_idle', or 'skipped'). 'delivered' means the recipient accepted a wakeup prompt; 'delivered_via_await' means it was already "
        + "blocked in await_events and received the reply inline; 'awaiting_mirror' means this host recorded the report for a parent on another computer and that computer reads it through the mirrored turn (no remote acknowledgment is implied); "
        + "'batched_pending_seal' and 'queued_for_idle' mean an owning batch handles the wake; "
        + "'failed' means no wakeup prompt or mirror publication could be accepted; 'ambiguous' means delivery was recorded as in flight but its outcome was never confirmed and it was not resent; "
        + "'skipped' means no wakeup was attempted or policy disabled it. For a cross-host report, 'local_publication' is 'accepted', 'not_published', or 'unknown' when a crash or outcome-write failure left mirror publication unconfirmed. "
        + "'delivered_to' names the recipient whenever the reply reached it, through an accepted wakeup prompt or an active await_events waiter; otherwise "
        + "'recipient_session_id' (when applicable), 'delivery_error' (on failure), and 'note' report status (do not resend a duplicate). With 'idempotency_key' the report is written to the ledger before it is acknowledged; retrying the same key from the "
        + "same session returns the original 'event_id' with 'deduplicated': true and never appends a second message or sends a second wakeup. "
        + "Also returns the typed result: 'outcome' (agreed|continue|blocked|needs_input), 'summary', 'artifacts', 'modified_files', 'exit_reason', 'reply_id', "
        + "the settled 'delivery_id', and 'structured_result'. An explicit 'delivery_id' must name an open delivery on this thread. "
        + "A reply that omits status, outcome, summary, artifacts, modified_files and delivery_id is conversational and changes no task; "
        + "idempotency_key only controls durable retries and does not make it a report. Legacy 'status' continues to keep the task Running; "
        + "'agreed'/'blocked' finish it, and 'needs_input' waits for the caller's answer.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray("thread_id", "message"),
        ["properties"] = new JsonObject
        {
            ["thread_id"] = new JsonObject { ["type"] = "string", ["description"] = "The collaboration thread id from the incoming message header." },
            ["message"] = new JsonObject { ["type"] = "string", ["description"] = "Concise reply, decision, or task deliverable." },
            ["status"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("continue", "agreed", "blocked"),
                ["description"] = "Legacy thread status. Use 'agreed' once both sides have reached consensus so no unnecessary follow-up turn is triggered.",
            },
            ["outcome"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("agreed", "continue", "blocked", "needs_input"),
                ["description"] = "Typed result. 'needs_input' records the question and leaves the task open for the delegator's answer.",
            },
            ["summary"] = new JsonObject { ["type"] = "string", ["description"] = "Optional concise result summary; defaults to the message text." },
            ["artifacts"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Optional artifact references (paths or URLs), stored exactly as sent and never opened. At most 64 entries of 512 characters each; a larger submission is rejected.",
            },
            ["modified_files"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Optional files you changed, stored exactly as sent and never opened. At most 64 entries of 512 characters each; a larger submission is rejected.",
            },
            ["delivery_id"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional open delivery id this reply settles (from delegate_task). Omit it to infer the open turn; an explicitly blank value is rejected.",
            },
            ["idempotency_key"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional stable key for this report. The reply is durably recorded before it is acknowledged; the same key from the same session returns the "
                    + "original event and never appends a second message or sends a second wakeup.",
            },
        },
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        var deliveryId = args.PresentString("delivery_id", out var deliveryPresent, out var deliveryMalformed);
        if (deliveryMalformed)
        {
            return Task.FromResult(CollabToolResult.Error(
                "'delivery_id' must be a string; omit it to use the open turn or pass an open delivery id."));
        }
        if (!TryOptionalString(args, "outcome", out var outcome, out var outcomeError))
        {
            return Task.FromResult(CollabToolResult.Error(outcomeError!));
        }
        if (!TryOptionalString(args, "status", out var status, out var statusError))
        {
            return Task.FromResult(CollabToolResult.Error(statusError!));
        }
        if (!TryOptionalString(args, "summary", out var summary, out var summaryError))
        {
            return Task.FromResult(CollabToolResult.Error(summaryError!));
        }
        if (!TryOptionalString(args, "idempotency_key", out var idempotencyKey, out var idempotencyError))
        {
            return Task.FromResult(CollabToolResult.Error(idempotencyError!));
        }
        if (!args.TryExactStringList("artifacts", out var artifacts, out var artifactsError))
        {
            return Task.FromResult(CollabToolResult.Error(artifactsError!));
        }
        if (!args.TryExactStringList("modified_files", out var modifiedFiles, out var modifiedError))
        {
            return Task.FromResult(CollabToolResult.Error(modifiedError!));
        }

        return ops.ReplyThreadAsync(callerItemId, new CollabReplyRequest(args.Str("thread_id") ?? "", args.Str("message") ?? "")
        {
            Status = status,
            Outcome = outcome,
            Summary = summary,
            Artifacts = artifacts,
            ModifiedFiles = modifiedFiles,
            DeliveryId = deliveryPresent ? deliveryId : null,
            IdempotencyKey = idempotencyKey,
        }, ct);
    }

    private static bool TryOptionalString(CollabToolArgs args, string key, out string? value, out string? error)
    {
        value = args.PresentString(key, out _, out var malformed);
        error = malformed ? $"'{key}' must be a string when present." : null;
        return !malformed;
    }
}
