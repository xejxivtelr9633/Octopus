using System.Text.RegularExpressions;

namespace Octopus.Core.Bots;

/// <summary>Result of assessing a bot group reply for provider errors vs delivery evidence (#426).</summary>
public sealed record BotGroupReplyAssessment(
    bool IsProviderError,
    string? Error,
    BotGroupTurnVerificationState VerificationState,
    string? VerificationNote);

/// <summary>
/// Conservative classifier that distinguishes short, unambiguous provider/API failure replies
/// (e.g. region restrictions, quota/rate limits, HTTP 401/403/429/5xx errors) from successful task output,
/// and distinguishes evidence-bearing completions from bare acknowledgements (#426).
/// </summary>
public static partial class BotGroupReplyClassifier
{
    private const int MaxErrorOnlyReplyLength = 420;

    /// <summary>
    /// Evaluates a finished turn reply alongside any recorded file changes to determine whether it is a provider error,
    /// an evidence-backed completion (<see cref="BotGroupTurnVerificationState.Verified"/>), or a bare reply needing
    /// verification (<see cref="BotGroupTurnVerificationState.NeedsVerification"/>).
    /// </summary>
    public static BotGroupReplyAssessment AssessReply(
        string? reply,
        IReadOnlyList<BotGroupFileChange>? impactedFiles = null)
    {
        var providerError = TryExtractProviderError(reply);
        if (!string.IsNullOrWhiteSpace(providerError))
        {
            return new BotGroupReplyAssessment(
                IsProviderError: true,
                Error: providerError,
                VerificationState: BotGroupTurnVerificationState.None,
                VerificationNote: providerError);
        }

        if (impactedFiles is { Count: > 0 })
        {
            return new BotGroupReplyAssessment(
                IsProviderError: false,
                Error: null,
                VerificationState: BotGroupTurnVerificationState.Verified,
                VerificationNote: $"{impactedFiles.Count} file(s) changed.");
        }

        if (string.IsNullOrWhiteSpace(reply))
        {
            return new BotGroupReplyAssessment(
                IsProviderError: false,
                Error: null,
                VerificationState: BotGroupTurnVerificationState.NeedsVerification,
                VerificationNote: "Empty reply; no delivery evidence recorded.");
        }

        var trimmed = reply.Trim();
        if (HasDeliveryEvidence(trimmed))
        {
            return new BotGroupReplyAssessment(
                IsProviderError: false,
                Error: null,
                VerificationState: BotGroupTurnVerificationState.Verified,
                VerificationNote: "Reply contains concrete delivery evidence.");
        }

        return new BotGroupReplyAssessment(
            IsProviderError: false,
            Error: null,
            VerificationState: BotGroupTurnVerificationState.NeedsVerification,
            VerificationNote: "Reply lacks concrete delivery evidence (files, test results, commit, or artifact).");
    }

    /// <summary>Returns true when <paramref name="reply"/> contains concrete engineering/delivery evidence.</summary>
    public static bool HasDeliveryEvidence(string reply)
    {
        if (string.IsNullOrWhiteSpace(reply))
        {
            return false;
        }

        if (reply.Contains("```", StringComparison.Ordinal))
        {
            return true;
        }

        return DeliveryEvidenceRegex().IsMatch(reply);
    }

    /// <summary>
    /// Returns a concise error summary when <paramref name="reply"/> is a short, error-only provider failure;
    /// otherwise returns <c>null</c> so normal work replies are never misclassified.
    /// </summary>
    public static string? TryExtractProviderError(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply))
        {
            return null;
        }

        var trimmed = reply.Trim();
        if (trimmed.Length > MaxErrorOnlyReplyLength || trimmed.Contains("```", StringComparison.Ordinal))
        {
            return null;
        }

        if (!ProviderErrorRegex().IsMatch(trimmed))
        {
            return null;
        }

        var firstLine = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? trimmed;
        return firstLine.Length > 200 ? firstLine[..200] + "…" : firstLine;
    }

    [GeneratedRegex(
        @"(?i)(\b(?:region\s+(?:is\s+)?not\s+supported|unsupported\s+region|not\s+available\s+in\s+your\s+(?:country|region)|country,\s*region,\s*or\s*territory\s+not\s+supported|insufficient_quota|rate[\s_-]?limit(?:\s+exceeded|\s+reached)?|quota\s+exceeded|invalid_api_key|authentication\s+failed|unauthorized\s+access)\b|(?:\b(?:api|http|provider|request|upstream)\s*(?:error|failed(?:\s+with)?)\b.*?\b(?:401|403|429|500|502|503|504)\b)|(?:\b(?:401|403|429|502|503)\b.*?\b(?:forbidden|unauthorized|too\s+many\s+requests|bad\s+gateway|service\s+unavailable|region)\b)|(?:地区限制|不支持当前地区|所在地区不可用|额度不足|配额已用尽|请求频率超限))",
        RegexOptions.CultureInvariant)]
    private static partial Regex ProviderErrorRegex();

    [GeneratedRegex(
        @"(?i)(?:https?://\S+|\bcommit\s+[0-9a-f]{7,40}\b|\b[0-9a-f]{7,40}\s+\(|(?<!\w)#[0-9]{1,6}\b|\bPR\s*#?\d+\b|\b(?:dotnet\s+(?:build|test)|npm\s+(?:test|run\s+build)|pytest|cargo\s+test|git\s+(?:commit|diff|push))\b|\b\d+\s+(?:tests?\s+)?(?:passed|succeeded|failed|skipped)\b|(?:通过|成功)\s*\d+\s*(?:个|项)?\s*(?:测试|用例)|\b[\w./\\-]+\.(?:cs|awaui|xaml|axaml|ts|tsx|js|jsx|json|xlf|md|yml|yaml|py|rs|go|sh|csproj|slnx|sql)\b|[+-]\d+\s*/\s*[+-]\d+|\+\d+\s+-\d+|(?:sha|提交|分支|产物|链接|diff|补丁)\s*[:：]\s*\S+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex DeliveryEvidenceRegex();
}
