using System.Text.RegularExpressions;
using Octopus.Core.Common;

namespace Octopus.Core.Bots.Channels;

/// <summary>
/// Redacts secrets, API keys, bot tokens, and sensitive <c>octopus://</c> deep link payloads
/// before sending outbound channel text or exporting diagnostic logs.
/// </summary>
public static partial class ChannelSecretRedactor
{
    public const string RedactedMarker = DeepLinkRedactor.RedactedMarker;

    // OpenAI / Anthropic / Stripe-like secret keys: sk-..., sk-ant-..., sk-proj-...
    [GeneratedRegex(@"\bsk-(?:ant-|proj-|live-|test-)?[A-Za-z0-9_\-]{20,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex SkKeyRegex();

    // GitHub personal/OAuth/fine-grained tokens
    [GeneratedRegex(@"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b|\bgithub_pat_[A-Za-z0-9_]{20,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex GitHubTokenRegex();

    // Telegram Bot API token: <bot_id>:<secret> — avoid leading \b so "/bot123456789:AA.../" URLs are also redacted!
    [GeneratedRegex(@"(?<![0-9])\d{6,12}:[A-Za-z0-9_\-]{20,}(?![A-Za-z0-9_\-])", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramTokenRegex();

    // Slack tokens
    [GeneratedRegex(@"\bxox[baprs]-[A-Za-z0-9\-]{16,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex SlackTokenRegex();

    // AWS Access Key ID
    [GeneratedRegex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", RegexOptions.CultureInvariant)]
    private static partial Regex AwsAccessKeyRegex();

    // Bearer / Basic Authorization headers
    [GeneratedRegex(@"(?i)(Bearer\s+)[A-Za-z0-9\-._~+/]{16,}=*", RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    // PEM private key blocks
    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----", RegexOptions.CultureInvariant)]
    private static partial Regex PemPrivateKeyRegex();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var result = DeepLinkRedactor.RedactText(text);
        result = PemPrivateKeyRegex().Replace(result, RedactedMarker);
        result = SkKeyRegex().Replace(result, RedactedMarker);
        result = GitHubTokenRegex().Replace(result, RedactedMarker);
        result = TelegramTokenRegex().Replace(result, RedactedMarker);
        result = SlackTokenRegex().Replace(result, RedactedMarker);
        result = AwsAccessKeyRegex().Replace(result, RedactedMarker);
        result = BearerTokenRegex().Replace(result, "$1" + RedactedMarker);
        return result;
    }
}
