using Octopus.App.Composition;
using Octopus.Storage;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings;

/// <summary>Bilingual settings shell strings kept out of XLIFF resources to avoid cross-track merge conflicts.</summary>
internal static class SettingsText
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
}
