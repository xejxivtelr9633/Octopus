using Octopus.Storage;

namespace Octopus.App.Shell.Keymap;

/// <summary>The one place that chooses a keymap by operating system.</summary>
public static class AppKeymapFactory
{
    public static IAppKeymap Create(ISettingsStore? settings = null) =>
        OperatingSystem.IsMacOS() ? new MacAppKeymap(settings) : new DefaultAppKeymap(settings);
}
