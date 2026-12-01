using Octopus.Storage;
using TKCode.Arc.Localization;

namespace Octopus.App.Shell.QuickJump;

internal static class QuickJumpText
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
}
