using Octopus.App.Composition;
using Octopus.Storage;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Shortcuts;

/// <summary>Bilingual strings for shortcut customization, kept out of XLIFF resources to avoid cross-track conflicts.</summary>
internal static class ShortcutText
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
                return AppHost.Get<ISettingsStore>().Current.Appearance.Language is { Length: > 0 } saved
                    ? saved
                    : "zh-CN";
            }
            catch
            {
                return "zh-CN";
            }
        }
    }

    public static bool IsChinese => Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string Get(string zh, string en) => IsChinese ? zh : en;

    public static string ResetAll => Get("恢复全部默认", "Reset All");
    public static string Reset => Get("恢复默认", "Reset");
    public static string Clear => Get("清除", "Clear");
    public static string Edit => Get("修改", "Edit");
    public static string PressShortcut => Get("按下快捷键… (Esc 取消)", "Press shortcut… (Esc to cancel)");
    public static string NotSet => Get("未设置", "Not set");
    public static string Modified => Get("已自定义", "Modified");
    public static string BuiltIn => Get("内置", "Built-in");
    public static string Replace => Get("替换绑定", "Replace");
    public static string Cancel => Get("取消", "Cancel");
    public static string NeedModifier => Get("请包含修饰键（Ctrl、Alt 或 ⌘）", "Include a modifier key (Ctrl, Alt, or ⌘)");
    public static string ClickToCustomizeHint => Get("点击右侧快捷键可录制新组合，支持清除与恢复默认。", "Click a shortcut badge to record a new key combination, clear it, or reset to default.");

    public static string ConflictMessage(string gestureHint, string conflictingNames) => Get(
        $"{gestureHint} 已被“{conflictingNames}”使用。替换并清除原绑定，还是取消？",
        $"{gestureHint} is already assigned to \"{conflictingNames}\". Replace the existing binding or cancel?");

    public static string NewBotTitle => Get("新建 Bot", "New Bot");
    public static string PreviousTabTitle => Get("上一个标签", "Previous tab");
    public static string NextTabTitle => Get("下一个标签", "Next tab");
    public static string TabNumberTitle(int index) => Get($"切换到第 {index} 个标签", $"Go to tab {index}");
}
