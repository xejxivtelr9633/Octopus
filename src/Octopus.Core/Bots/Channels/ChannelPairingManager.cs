using System.Security.Cryptography;

namespace Octopus.Core.Bots.Channels;

public enum ChannelPairingVerifyOutcome
{
    Success,
    InvalidCode,
    Expired,
    RateLimited,
}

public sealed record ChannelPairingVerifyResult(
    ChannelPairingVerifyOutcome Outcome,
    ChannelPendingRequest? MatchedRequest = null);

/// <summary>
/// Generates and verifies 8-character pairing codes (<c>XXXX-XXXX</c>, confusable-free alphabet,
/// 1-hour expiry, single-use, max 3 pending per channel, max 5 verification attempts per sender per hour).
/// </summary>
public sealed class ChannelPairingManager
{
    // 32 unambiguous uppercase alphanumeric characters (excludes 0, O, 1, I, L).
    public const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    public const int CodeLength = 8;
    public const int MaxPendingPerChannel = ChannelAccess.MaxPendingRequests;
    public const int MaxAttemptsPerSenderPerHour = 5;
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan RateLimitWindow = TimeSpan.FromHours(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<DateTimeOffset>> _attemptLog = new(StringComparer.Ordinal);

    /// <summary>Generates a cryptographically random pairing code formatted as <c>XXXX-XXXX</c>.</summary>
    public static string GenerateCode()
    {
        Span<char> chars = stackalloc char[CodeLength + 1];
        for (var i = 0; i < CodeLength; i++)
        {
            var target = i >= 4 ? i + 1 : i;
            chars[target] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }
        chars[4] = '-';
        return new string(chars);
    }

    /// <summary>Normalizes user-entered codes (accepts <c>XXXX-XXXX</c>, <c>XXXXXXXX</c>, or <c>pair-XXXXXXXX</c>).</summary>
    public static string NormalizeCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim();
        if (s.StartsWith("pair-", StringComparison.OrdinalIgnoreCase))
        {
            s = s[5..];
        }
        Span<char> clean = stackalloc char[CodeLength];
        var len = 0;
        foreach (var ch in s)
        {
            if (ch is '-' or ' ' or '_') continue;
            if (len >= CodeLength) return string.Empty;
            clean[len++] = char.ToUpperInvariant(ch);
        }
        if (len != CodeLength) return string.Empty;
        return $"{new string(clean[..4])}-{new string(clean[4..])}";
    }

    /// <summary>Prunes expired pending requests from <paramref name="access"/>.</summary>
    public static void PruneExpired(ChannelAccess access, DateTimeOffset now)
    {
        access.PendingRequests.RemoveAll(r => r is null || r.ExpiresAt <= now);
    }

    /// <summary>
    /// Creates or reuses an active pending pairing request for <paramref name="sender"/>.
    /// Enforces at most <see cref="MaxPendingPerChannel"/> (3) active pending requests per channel.
    /// Returns <c>null</c> if the pending queue is full for a different sender.
    /// </summary>
    public static ChannelPendingRequest? CreateOrReusePendingRequest(
        ChannelAccess access,
        ChannelIdentity sender,
        string? conversationKey,
        string? sampleMessage,
        DateTimeOffset now)
    {
        PruneExpired(access, now);

        var existing = access.PendingRequests.FirstOrDefault(r =>
            string.Equals(r.Sender.Id, sender.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            existing.Sender.Name = string.IsNullOrWhiteSpace(sender.Name) ? existing.Sender.Name : sender.Name;
            existing.Sender.Handle = string.IsNullOrWhiteSpace(sender.Handle) ? existing.Sender.Handle : sender.Handle;
            if (!string.IsNullOrWhiteSpace(conversationKey)) existing.ConversationKey = conversationKey;
            return existing;
        }

        if (access.PendingRequests.Count >= MaxPendingPerChannel)
        {
            return null;
        }

        string code;
        do
        {
            code = GenerateCode();
        } while (access.PendingRequests.Any(r => string.Equals(r.Code, code, StringComparison.Ordinal)));

        var excerpt = string.IsNullOrWhiteSpace(sampleMessage)
            ? null
            : sampleMessage.Trim().Length > 80
                ? sampleMessage.Trim()[..80]
                : sampleMessage.Trim();

        var request = new ChannelPendingRequest
        {
            Code = code,
            Sender = new ChannelIdentity
            {
                Id = sender.Id,
                Name = sender.Name,
                Handle = sender.Handle,
                AddedAt = now,
            },
            ConversationKey = conversationKey,
            SampleMessage = excerpt,
            CreatedAt = now,
            ExpiresAt = now.Add(CodeLifetime),
        };
        access.PendingRequests.Add(request);
        return request;
    }

    /// <summary>
    /// Creates an owner-initiated pairing code (for the onboarding wizard) so the first person who sends
    /// <c>/pair CODE</c> or opens the deep link claims ownership when no owners exist, or joins the allowlist.
    /// </summary>
    public static ChannelPendingRequest CreateHostIssuedCode(ChannelAccess access, DateTimeOffset now)
    {
        PruneExpired(access, now);
        while (access.PendingRequests.Count >= MaxPendingPerChannel)
        {
            access.PendingRequests.RemoveAt(0);
        }

        string code;
        do
        {
            code = GenerateCode();
        } while (access.PendingRequests.Any(r => string.Equals(r.Code, code, StringComparison.Ordinal)));

        var request = new ChannelPendingRequest
        {
            Code = code,
            Sender = new ChannelIdentity { Id = "", Name = "Pending pairing", AddedAt = now },
            CreatedAt = now,
            ExpiresAt = now.Add(CodeLifetime),
        };
        access.PendingRequests.Add(request);
        return request;
    }

    /// <summary>
    /// Verifies a code submitted by <paramref name="sender"/> against <paramref name="access"/>.
    /// Enforces per-sender rate limit (5 attempts/hour), 1-hour expiry, and single-use consumption.
    /// </summary>
    public ChannelPairingVerifyResult TryVerify(
        string bindingId,
        ChannelAccess access,
        ChannelIdentity sender,
        string? rawCode,
        DateTimeOffset now)
    {
        var senderKey = $"{bindingId}:{sender.Id}";
        lock (_gate)
        {
            if (!_attemptLog.TryGetValue(senderKey, out var attempts))
            {
                attempts = [];
                _attemptLog[senderKey] = attempts;
            }
            var cutoff = now - RateLimitWindow;
            attempts.RemoveAll(t => t <= cutoff);
            if (attempts.Count >= MaxAttemptsPerSenderPerHour)
            {
                return new ChannelPairingVerifyResult(ChannelPairingVerifyOutcome.RateLimited);
            }
            attempts.Add(now);
        }

        var normalized = NormalizeCode(rawCode);
        if (string.IsNullOrEmpty(normalized))
        {
            return new ChannelPairingVerifyResult(ChannelPairingVerifyOutcome.InvalidCode);
        }

        var match = access.PendingRequests.FirstOrDefault(r =>
            string.Equals(NormalizeCode(r.Code), normalized, StringComparison.Ordinal));
        if (match is null)
        {
            return new ChannelPairingVerifyResult(ChannelPairingVerifyOutcome.InvalidCode);
        }

        if (match.ExpiresAt <= now)
        {
            access.PendingRequests.Remove(match);
            return new ChannelPairingVerifyResult(ChannelPairingVerifyOutcome.Expired);
        }

        // If the request was bound to a specific sender, verify it matches (host-issued codes have empty Sender.Id).
        if (!string.IsNullOrEmpty(match.Sender.Id)
            && !string.Equals(match.Sender.Id, sender.Id, StringComparison.Ordinal))
        {
            return new ChannelPairingVerifyResult(ChannelPairingVerifyOutcome.InvalidCode);
        }

        // Single-use: remove immediately on match.
        access.PendingRequests.Remove(match);

        var identity = new ChannelIdentity
        {
            Id = sender.Id,
            Name = sender.Name,
            Handle = sender.Handle,
            AddedAt = now,
        };

        // Host-issued pairing with no owners yet promotes the first paired user to owner; otherwise add to Allowed.
        if (string.IsNullOrEmpty(match.Sender.Id) && access.Owners.Count == 0)
        {
            access.Owners.Add(identity);
        }
        else if (!access.IsAllowed(sender.Id))
        {
            access.Allowed.Add(identity);
        }

        return new ChannelPairingVerifyResult(ChannelPairingVerifyOutcome.Success, match);
    }
}
