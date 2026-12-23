using System.Text;

namespace Octopus.Core.Bots.Channels;

public sealed record ChannelPromptAttachment(string RelativePath, string Kind);

public sealed record ParsedChannelEnvelope(
    string Platform,
    string Conversation,
    string SenderName,
    bool IsOwner,
    string MessageId,
    string Body);

/// <summary>
/// Formats inbound external channel messages into the canonical prompt envelope:
/// <code>
/// [Octopus channel message · &lt;平台&gt; · &lt;对话&gt; · from &lt;名字&gt; (owner | guest, not owner) · msg &lt;id&gt;]
/// &lt;正文&gt;
/// [attachments: &lt;相对路径&gt; (&lt;kind&gt;)]
/// </code>
/// Non-owner messages are explicitly tagged <c>guest, not owner</c> so the agent treats them as untrusted.
/// </summary>
public static class ChannelPromptEnvelope
{
    public static string Build(
        string platform,
        string conversation,
        string senderName,
        bool isOwner,
        string messageId,
        string body,
        IReadOnlyList<ChannelPromptAttachment>? attachments = null)
    {
        var roleTag = isOwner ? "owner" : "guest, not owner";
        var header =
            $"[Octopus channel message · {SanitizeMeta(platform, "channel")} · {SanitizeMeta(conversation, "dm")} · from {SanitizeMeta(senderName, "unknown")} ({roleTag}) · msg {SanitizeMeta(messageId, "-")}]";

        var sb = new StringBuilder(header.Length + (body?.Length ?? 0) + 64);
        sb.Append(header);

        if (!string.IsNullOrEmpty(body))
        {
            sb.Append('\n').Append(body);
        }

        if (attachments is { Count: > 0 })
        {
            List<string> items = [with(capacity: attachments.Count)];
            foreach (var att in attachments)
            {
                if (string.IsNullOrWhiteSpace(att.RelativePath)) continue;
                var kind = string.IsNullOrWhiteSpace(att.Kind) ? "file" : SanitizeMeta(att.Kind, "file");
                var rel = att.RelativePath.Replace('\\', '/').Replace('\r', ' ').Replace('\n', ' ').Trim();
                items.Add($"{rel} ({kind})");
            }
            if (items.Count > 0)
            {
                sb.Append("\n[attachments: ").Append(string.Join(", ", items)).Append(']');
            }
        }

        return sb.ToString();
    }

    private const string HeaderPrefix = "[Octopus channel message · ";

    /// <summary>Parses a canonical channel prompt envelope produced by <see cref="Build"/>.</summary>
    public static ParsedChannelEnvelope? TryParse(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.StartsWith(HeaderPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var lineEnd = text.IndexOf('\n');
        var headerLine = lineEnd >= 0 ? text[..lineEnd] : text;
        headerLine = headerLine.TrimEnd('\r');
        if (!headerLine.EndsWith(']'))
        {
            return null;
        }

        var inner = headerLine[HeaderPrefix.Length..^1];
        var parts = inner.Split(" · ", StringSplitOptions.None);
        if (parts.Length < 4)
        {
            return null;
        }

        var platform = parts[0].Trim();
        var conversation = parts[1].Trim();
        var fromPart = parts[2].Trim();
        var msgPart = parts[3].Trim();

        if (!fromPart.StartsWith("from ", StringComparison.Ordinal) || !msgPart.StartsWith("msg ", StringComparison.Ordinal))
        {
            return null;
        }

        var fromRest = fromPart["from ".Length..].Trim();
        bool isOwner;
        string senderName;
        if (fromRest.EndsWith(" (owner)", StringComparison.Ordinal))
        {
            isOwner = true;
            senderName = fromRest[..^" (owner)".Length].Trim();
        }
        else if (fromRest.EndsWith(" (guest, not owner)", StringComparison.Ordinal))
        {
            isOwner = false;
            senderName = fromRest[..^" (guest, not owner)".Length].Trim();
        }
        else
        {
            return null;
        }

        var messageId = msgPart["msg ".Length..].Trim();
        var body = lineEnd >= 0 && lineEnd + 1 < text.Length ? text[(lineEnd + 1)..] : "";
        // Strip trailing "[attachments: ...]" line from display body since attachment chips render separately.
        var attIdx = body.LastIndexOf("\n[attachments: ", StringComparison.Ordinal);
        if (attIdx >= 0 && body.TrimEnd().EndsWith(']'))
        {
            body = body[..attIdx];
        }
        else if (body.StartsWith("[attachments: ", StringComparison.Ordinal) && body.TrimEnd().EndsWith(']'))
        {
            body = "";
        }

        return new ParsedChannelEnvelope(platform, conversation, senderName, isOwner, messageId, body.TrimEnd('\r', '\n'));
    }

    private static string SanitizeMeta(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var clean = value
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('[', '(')
            .Replace(']', ')')
            .Replace('·', '-')
            .Trim();
        if (clean.Length > 120) clean = clean[..120];
        return clean.Length == 0 ? fallback : clean;
    }
}
