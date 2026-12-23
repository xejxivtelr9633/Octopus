namespace Octopus.Core.Bots.Channels;

public enum ChannelCommandKind
{
    None,
    New,
    Stop,
    Status,
    Help,
    Pair,
    Approve,
    Deny,
}

public sealed record ChannelParsedCommand(
    ChannelCommandKind Kind,
    string? Argument = null,
    int? ApprovalNumber = null)
{
    public static readonly ChannelParsedCommand None = new(ChannelCommandKind.None);
    public bool IsCommand => Kind != ChannelCommandKind.None;
}

/// <summary>
/// Parses built-in channel slash commands: <c>/new</c>, <c>/stop</c>, <c>/status</c>, <c>/help</c>,
/// <c>/pair &lt;code&gt;</c>, <c>/y &lt;n&gt;</c>, <c>/n &lt;n&gt;</c>, plus Telegram <c>/start pair-XXXXXXXX</c> deep links.
/// </summary>
public static class ChannelCommandParser
{
    public static ChannelParsedCommand Parse(string? text, string? botHandle = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return ChannelParsedCommand.None;
        var trimmed = text.Trim();
        if (!trimmed.StartsWith('/')) return ChannelParsedCommand.None;

        var firstSpace = trimmed.IndexOfAny([' ', '\t', '\r', '\n']);
        var rawCmd = firstSpace < 0 ? trimmed : trimmed[..firstSpace];
        var rest = firstSpace < 0 ? string.Empty : trimmed[(firstSpace + 1)..].Trim();

        // Support Telegram group syntax "/cmd@my_bot args" — verify target handle matches this channel's bot when known.
        var atIdx = rawCmd.IndexOf('@');
        if (atIdx > 0)
        {
            var targetHandle = rawCmd[(atIdx + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(botHandle))
            {
                var expected = botHandle.Trim().TrimStart('@');
                if (!string.IsNullOrWhiteSpace(expected)
                    && !string.Equals(targetHandle, expected, StringComparison.OrdinalIgnoreCase))
                {
                    return ChannelParsedCommand.None;
                }
            }
        }
        var cmd = (atIdx > 0 ? rawCmd[..atIdx] : rawCmd).ToLowerInvariant();

        switch (cmd)
        {
            case "/new":
                return new ChannelParsedCommand(ChannelCommandKind.New, string.IsNullOrEmpty(rest) ? null : rest);
            case "/stop":
                return new ChannelParsedCommand(ChannelCommandKind.Stop);
            case "/status":
                return new ChannelParsedCommand(ChannelCommandKind.Status);
            case "/help":
                return new ChannelParsedCommand(ChannelCommandKind.Help);
            case "/pair":
                return new ChannelParsedCommand(ChannelCommandKind.Pair, string.IsNullOrEmpty(rest) ? null : rest);
            case "/start":
                if (rest.StartsWith("pair-", StringComparison.OrdinalIgnoreCase))
                {
                    var code = rest[5..].Trim();
                    return new ChannelParsedCommand(ChannelCommandKind.Pair, string.IsNullOrEmpty(code) ? null : code);
                }
                return ChannelParsedCommand.None;
            case "/y":
                return TryParseApprovalNumber(rest, out var approveNum)
                    ? new ChannelParsedCommand(ChannelCommandKind.Approve, rest, approveNum)
                    : new ChannelParsedCommand(ChannelCommandKind.Approve, string.IsNullOrEmpty(rest) ? null : rest);
            case "/n":
                return TryParseApprovalNumber(rest, out var denyNum)
                    ? new ChannelParsedCommand(ChannelCommandKind.Deny, rest, denyNum)
                    : new ChannelParsedCommand(ChannelCommandKind.Deny, string.IsNullOrEmpty(rest) ? null : rest);
            default:
                return ChannelParsedCommand.None;
        }
    }

    private static bool TryParseApprovalNumber(string arg, out int number)
    {
        number = 0;
        if (string.IsNullOrWhiteSpace(arg)) return false;
        var token = arg.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)[0];
        if (token.StartsWith('#')) token = token[1..];
        return int.TryParse(token, out number) && number > 0;
    }
}
