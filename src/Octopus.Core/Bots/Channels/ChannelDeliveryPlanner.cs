namespace Octopus.Core.Bots.Channels;

/// <summary>Describes whether a streaming/delivery mode is available for a given channel capability set.</summary>
public sealed record ChannelDeliveryModeOption(
    string Mode,
    bool Supported,
    bool Recommended,
    string? DisabledReason);

/// <summary>
/// Selects effective delivery/streaming modes based on channel capabilities and DM vs group rules:
/// DM picks the first supported mode in <c>native &gt; draft &gt; edit &gt; blocks &gt; final</c>.
/// Groups keep <c>native</c> (cards update in place without spamming), and degrade all other modes by one notch.
/// </summary>
public static class ChannelDeliveryPlanner
{
    private static readonly string[] OrderedModes =
    [
        ChannelStreamModes.Native,
        ChannelStreamModes.Draft,
        ChannelStreamModes.Edit,
        ChannelStreamModes.Blocks,
        ChannelStreamModes.Final,
    ];

    public static bool IsModeSupported(ChannelCapabilities? capabilities, string mode, bool isGroup = false)
    {
        var caps = capabilities ?? new ChannelCapabilities();
        var streamingMode = caps.Streaming?.Mode?.Trim().ToLowerInvariant() ?? "none";
        return ChannelStreamModes.Normalize(mode) switch
        {
            ChannelStreamModes.Native => streamingMode == ChannelStreamModes.Native,
            ChannelStreamModes.Draft => !isGroup && streamingMode == ChannelStreamModes.Draft,
            ChannelStreamModes.Edit => caps.Edit || streamingMode == ChannelStreamModes.Edit,
            ChannelStreamModes.Blocks => true,
            ChannelStreamModes.Final => true,
            _ => true,
        };
    }

    public static string? GetDisabledReason(ChannelCapabilities? capabilities, string mode, bool isGroup = false)
    {
        if (IsModeSupported(capabilities, mode, isGroup)) return null;
        return ChannelStreamModes.Normalize(mode) switch
        {
            ChannelStreamModes.Native => "Platform does not support native streaming cards.",
            ChannelStreamModes.Draft => isGroup
                ? "Draft streaming is only supported in direct messages."
                : "Platform does not support draft streaming.",
            ChannelStreamModes.Edit => "Platform does not support editing sent messages.",
            _ => "Unsupported by this platform.",
        };
    }

    /// <summary>Resolves the effective delivery mode for a DM or group conversation.</summary>
    public static string Resolve(ChannelCapabilities? capabilities, ChannelDelivery? delivery, bool isGroup)
    {
        var requested = ChannelStreamModes.Normalize(
            isGroup ? delivery?.GroupStreamMode : delivery?.StreamMode);

        if (requested == ChannelStreamModes.Auto)
        {
            return ResolveAuto(capabilities, isGroup);
        }

        if (IsModeSupported(capabilities, requested, isGroup))
        {
            return requested;
        }

        // Degrade downward from requested mode to the first supported mode.
        var idx = Array.IndexOf(OrderedModes, requested);
        if (idx < 0) idx = 0;
        for (var i = idx + 1; i < OrderedModes.Length; i++)
        {
            if (IsModeSupported(capabilities, OrderedModes[i], isGroup))
            {
                return OrderedModes[i];
            }
        }
        return ChannelStreamModes.Final;
    }

    private static string ResolveAuto(ChannelCapabilities? capabilities, bool isGroup)
    {
        var dmMode = ResolveFirstSupported(capabilities, isGroup: false);
        if (!isGroup)
        {
            return dmMode;
        }

        // Group rule: native does NOT degrade (in-place card update avoids spamming).
        if (dmMode == ChannelStreamModes.Native)
        {
            return ChannelStreamModes.Native;
        }

        // All other modes degrade one notch in groups (e.g. Telegram draft -> edit, edit -> blocks, blocks -> final).
        var dmIdx = Array.IndexOf(OrderedModes, dmMode);
        if (dmIdx < 0) return ChannelStreamModes.Final;
        for (var i = dmIdx + 1; i < OrderedModes.Length; i++)
        {
            if (IsModeSupported(capabilities, OrderedModes[i], isGroup: true))
            {
                return OrderedModes[i];
            }
        }
        return ChannelStreamModes.Final;
    }

    private static string ResolveFirstSupported(ChannelCapabilities? capabilities, bool isGroup)
    {
        foreach (var mode in OrderedModes)
        {
            if (IsModeSupported(capabilities, mode, isGroup))
            {
                return mode;
            }
        }
        return ChannelStreamModes.Final;
    }

    /// <summary>Lists all concrete modes with support and recommendation flags for UI pickers.</summary>
    public static IReadOnlyList<ChannelDeliveryModeOption> GetOptions(ChannelCapabilities? capabilities, bool isGroup = false)
    {
        var recommended = ResolveAuto(capabilities, isGroup);
        List<ChannelDeliveryModeOption> list = [with(capacity: OrderedModes.Length)];
        foreach (var mode in OrderedModes)
        {
            var supported = IsModeSupported(capabilities, mode, isGroup);
            list.Add(new ChannelDeliveryModeOption(
                Mode: mode,
                Supported: supported,
                Recommended: supported && mode == recommended,
                DisabledReason: supported ? null : GetDisabledReason(capabilities, mode, isGroup)));
        }
        return list;
    }
}
