using System.Text;

namespace Octopus.App.AgentGui.Live;

// A checkpoint of visible evidence, not an inferred plan. Never promote assistant reports to user instructions.
internal sealed record AwSessionTaskMemory
{
    public string? Initial { get; init; }
    public string[] Requests { get; init; } = [];
    public string? Continuation { get; init; }
    public string[] Reports { get; init; } = [];
    public string[] Tasks { get; init; } = [];

    public AwSessionTaskMemory Advance(IEnumerable<AwTimelineMessageItem> messages, IEnumerable<AwWorkflowTaskItem> tasks)
    {
        var initial = Initial;
        var continuation = Continuation;
        var requests = new List<string>(Requests);
        var reports = new List<string>(Reports);
        foreach (var message in messages)
        {
            if (message.Kind == AwTimelineItemKind.User)
            {
                var text = message.VisibleUserText.Trim();
                // Collaboration turns also use the user-role transport, but are not owner instructions.
                // Keep them out of the persistent owner-request checkpoint on this pre-card-renderer base.
                if (text.Length == 0 || message.IsCollabTaskMessage || message.IsCollabSignal
                    || text.StartsWith("[Octopus Collab", StringComparison.Ordinal)
                    || text.StartsWith("[Message from peer session ", StringComparison.Ordinal)
                    || text.StartsWith("[Delegated task ", StringComparison.Ordinal)
                    || text.StartsWith("[Cross-Bot Message from ", StringComparison.Ordinal)) continue;
                continuation = null;
                if (initial is null)
                {
                    initial = Excerpt(text, 1500);
                }
                else if (IsContinuation(text))
                {
                    continuation = text;
                }
                else
                {
                    Remember(requests, Excerpt(text, 800), 16);
                }
            }
            else if (message.Kind == AwTimelineItemKind.Assistant)
            {
                var reply = string.IsNullOrWhiteSpace(message.MarkdownText) ? message.Text : message.MarkdownText;
                if (!string.IsNullOrWhiteSpace(reply))
                {
                    Remember(reports, Excerpt(reply.Trim(), 700), 5);
                }
            }
        }

        var plan = tasks.OrderBy(static t => t.IsCompleted).Take(10).Select(t => Excerpt($"[{t.Status}] {t.DisplayTitle}", 120)).ToArray();
        return new AwSessionTaskMemory
        {
            Initial = initial,
            Continuation = continuation,
            Requests = requests.ToArray(),
            Reports = reports.ToArray(),
            Tasks = plan.Length == 0 ? Tasks : plan,
        };
    }

    public string Render()
    {
        if (string.IsNullOrWhiteSpace(Initial)) return string.Empty;
        var text = new StringBuilder("### Initial user request\n").AppendLine(Initial);
        AppendSection("User follow-ups (oldest first)", Requests, 3);
        if (Continuation is not null) text.AppendLine("Latest continuation:").AppendLine(Continuation);
        AppendSection("Prior assistant reports (verify before relying on them)", Reports, 2);
        AppendSection("Last reported task list", Tasks, 10);
        text.Append("Use newer user instructions to resolve conflicts. Continue unfinished work, not superseded requests.");
        return text.ToString().Replace("<session_handoff>", "&lt;session_handoff&gt;", StringComparison.Ordinal)
            .Replace("</session_handoff>", "&lt;/session_handoff&gt;", StringComparison.Ordinal);

        void AppendSection(string title, string[] items, int fullEntries)
        {
            if (items.Length == 0) return;
            text.Append("\n### ").AppendLine(title);
            // Keep older decisions in shorter form rather than letting large pastes evict them entirely.
            for (var i = 0; i < items.Length; i++)
            {
                text.AppendLine(i < items.Length - fullEntries ? Excerpt(items[i], 120) : items[i]);
            }
        }
    }

    private static void Remember(List<string> items, string value, int limit)
    {
        items.Remove(value);
        items.Add(value);
        if (items.Count > limit) items.RemoveAt(0);
    }

    private static bool IsContinuation(string text) => text.Length <= 40 && text.TrimEnd('.', '!', '。', '！').ToLowerInvariant() is
        "继续" or "请继续" or "继续吧" or "continue" or "please continue" or "go on" or "keep going";

    // The actual request often follows pasted logs or code.
    private static string Excerpt(string text, int limit) =>
        text.Length <= limit ? text : string.Concat(text.AsSpan(0, limit / 2 - 3), "\n…\n", text.AsSpan(text.Length - limit / 2));
}
