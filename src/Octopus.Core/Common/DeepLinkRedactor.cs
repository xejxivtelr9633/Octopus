using System.Text.RegularExpressions;

namespace Octopus.Core.Common;

/// <summary>
/// Redacts sensitive query strings and fragments from <c>octopus://</c> deep links before writing to startup logs,
/// crash breadcrumbs, or diagnostic exports so API keys and pairing tokens never touch disk in plaintext.
/// </summary>
public static partial class DeepLinkRedactor
{
    public const string RedactedMarker = "[REDACTED]";

    // Matches any octopus://<host><optional-path> followed by a query (?...) or fragment (#...).
    [GeneratedRegex(@"(?i)\boctopus://([a-z0-9._-]+(?:/[a-z0-9._~:/@!$&'()*+,;=%-]*)?)([?#][^\s""'<>]+)", RegexOptions.CultureInvariant)]
    private static partial Regex OctopusUriWithPayloadRegex();

    /// <summary>Returns a safe log representation of <paramref name="uri"/> with query and fragment redacted.</summary>
    public static string RedactUri(Uri? uri)
    {
        if (uri is null) return string.Empty;
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase))
        {
            return RedactText(uri.OriginalString);
        }

        var path = uri.AbsolutePath is "/" ? string.Empty : uri.AbsolutePath.TrimEnd('/');
        var prefix = $"octopus://{uri.Host}{path}";
        var hasQuery = !string.IsNullOrEmpty(uri.Query);
        var hasFragment = !string.IsNullOrEmpty(uri.Fragment);
        if (hasQuery)
        {
            return prefix + "?" + RedactedMarker;
        }
        if (hasFragment)
        {
            return prefix + "#" + RedactedMarker;
        }
        return prefix;
    }

    /// <summary>Redacts a single command-line argument if it carries an <c>octopus://</c> URI.</summary>
    public static string RedactArgument(string? arg)
    {
        if (string.IsNullOrEmpty(arg)) return string.Empty;
        var trimmed = arg.Trim();
        if (trimmed.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            {
                return RedactUri(uri);
            }
            var q = trimmed.IndexOfAny(['?', '#']);
            return q >= 0 ? trimmed[..q] + trimmed[q] + RedactedMarker : trimmed;
        }
        return RedactText(arg);
    }

    /// <summary>Redacts any embedded <c>octopus://...?</c> or <c>octopus://...#</c> payloads inside arbitrary text.</summary>
    public static string RedactText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        if (!text.Contains("octopus://", StringComparison.OrdinalIgnoreCase)) return text;
        return OctopusUriWithPayloadRegex().Replace(text, match =>
        {
            var sep = match.Groups[2].Value[0];
            return $"octopus://{match.Groups[1].Value}{sep}{RedactedMarker}";
        });
    }
}
