using Octopus.Storage;
using TKCode.Arc.Localization;

namespace Octopus.App.Sidebar;

internal static class ProjectRailAccessibilityText
{
    public static string Language
    {
        get
        {
            var current = ArcLanguage.Current.ToString();
            if (!string.IsNullOrWhiteSpace(current))
            {
                return current;
            }
            try
            {
                return Composition.AppHost.Get<ISettingsStore>().Current.Appearance.Language is { Length: > 0 } saved
                    ? saved
                    : "zh-CN";
            }
            catch
            {
                return "zh-CN";
            }
        }
    }

    private static bool Chinese => Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string Get(string zh, string en) => Chinese ? zh : en;

    public static string FormatActivityStatus(bool needsInput, bool hasError, bool isWorking, bool isDone)
    {
        var parts = new List<string>(4);
        if (needsInput) parts.Add(Get("等待输入", "Waiting"));
        if (hasError) parts.Add(Get("错误", "Error"));
        if (isWorking) parts.Add(Get("运行中", "Working"));
        if (isDone) parts.Add(Get("已完成", "Done"));
        return parts.Count == 0 ? "" : string.Join(Get("、", ", "), parts);
    }

    public static string FormatProjectAccessibleName(string name, bool needsInput, bool hasError, bool isWorking, bool isDone)
    {
        var status = FormatActivityStatus(needsInput, hasError, isWorking, isDone);
        return string.IsNullOrEmpty(status) ? name : $"{name}, {status}";
    }

    public static string FormatProjectHelpText(string name, bool isCurrent, bool needsInput, bool hasError, bool isWorking, bool isDone, bool canMoveUp, bool canMoveDown)
    {
        var parts = new List<string>(4);
        if (isCurrent) parts.Add(Get("当前项目", "Current project"));
        var status = FormatActivityStatus(needsInput, hasError, isWorking, isDone);
        if (!string.IsNullOrEmpty(status))
        {
            parts.Add(Get($"状态：{status}", $"Status: {status}"));
        }
        if (canMoveUp || canMoveDown)
        {
            parts.Add(Get("按 Alt+↑ 或 Alt+↓ 调整顺序", "Press Alt+Up or Alt+Down to reorder"));
        }
        return parts.Count == 0 ? name : string.Join(" · ", parts);
    }

    public static string FormatGroupAccessibleName(string name, int count, bool isExpanded, bool needsInput, bool hasError, bool isWorking, bool isDone)
    {
        var parts = new List<string>(4)
        {
            name,
            Get($"{count} 个项目", $"{count} project(s)"),
            isExpanded ? Get("已展开", "Expanded") : Get("已折叠", "Collapsed"),
        };
        var status = FormatActivityStatus(needsInput, hasError, isWorking, isDone);
        if (!string.IsNullOrEmpty(status))
        {
            parts.Add(status);
        }
        return string.Join(", ", parts);
    }

    public static string FormatGroupHelpText(bool isExpanded, bool canMoveUp, bool canMoveDown)
    {
        var parts = new List<string>(2)
        {
            isExpanded ? Get("按 Enter 或空格折叠项目组", "Press Enter or Space to collapse group") : Get("按 Enter 或空格展开项目组", "Press Enter or Space to expand group"),
        };
        if (canMoveUp || canMoveDown)
        {
            parts.Add(Get("按 Alt+↑ 或 Alt+↓ 调整顺序", "Press Alt+Up or Alt+Down to reorder"));
        }
        return string.Join(" · ", parts);
    }
}
