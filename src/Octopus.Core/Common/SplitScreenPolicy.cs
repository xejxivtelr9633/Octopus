namespace Octopus.Core.Common;

/// <summary>
/// Pure split-screen policy limiting the number of simultaneous dock tab groups per screen (#376).
/// When the display count is missing, zero, or outside the supported range (<c>1..4</c>),
/// the policy treats the display configuration as a single screen (cap = 4 groups).
/// </summary>
public static class SplitScreenPolicy
{
    public const int MaxGroupsPerScreen = 4;
    public const int MaxSupportedScreens = 4;

    /// <summary>
    /// Normalizes a reported display count into the supported range <c>[1, 4]</c>.
    /// Null, non-positive, or out-of-range (&gt; 4) counts fall back to <c>1</c>.
    /// </summary>
    public static int NormalizeScreenCount(int? screenCount) =>
        screenCount is >= 1 and <= MaxSupportedScreens ? screenCount.Value : 1;

    /// <summary>Returns the maximum dock groups allowed inside a single window on one screen (always 4).</summary>
    public static int GetMaxGroupsPerWindow(int? screenCount = null)
    {
        _ = NormalizeScreenCount(screenCount);
        return MaxGroupsPerScreen;
    }

    /// <summary>Returns the maximum combined dock groups allowed across <paramref name="screenCount"/> screens.</summary>
    public static int GetMaxTotalGroups(int? screenCount) =>
        NormalizeScreenCount(screenCount) * MaxGroupsPerScreen;

    /// <summary>Returns true when creating one additional split group in a window with <paramref name="currentGroupCount"/> groups is permitted.</summary>
    public static bool CanCreateSplitGroup(int currentGroupCount, int? screenCount = null) =>
        currentGroupCount < GetMaxGroupsPerWindow(screenCount);
}
