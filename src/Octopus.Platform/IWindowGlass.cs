namespace Octopus.Platform;

/// <summary>Native backdrop material requested for glass themes.</summary>
public enum WindowGlassMaterial
{
    None,
    Sidebar,
    UnderWindow,
    Hud,
    Liquid,
}

/// <summary>Relevant OS accessibility preferences that govern glass rendering and motion.</summary>
public sealed record PlatformAccessibilityState(bool ReduceTransparency, bool ReduceMotion)
{
    public static readonly PlatformAccessibilityState Default = new(false, false);
}

/// <summary>
/// Configures platform-native window vibrancy (e.g. macOS <c>NSVisualEffectView</c> material and appearance) and queries
/// OS transparency/motion accessibility settings. Never throws.
/// </summary>
public interface IWindowGlass
{
    PlatformAccessibilityState GetAccessibilityState();

    void Apply(IntPtr nativeWindowHandle, WindowGlassMaterial material, bool dark);
}

/// <summary>No-op fallback for platforms where Avalonia's own <c>TransparencyLevelHint</c> suffices, and for headless tests.</summary>
public sealed class NoWindowGlass : IWindowGlass
{
    public PlatformAccessibilityState GetAccessibilityState() => PlatformAccessibilityState.Default;

    public void Apply(IntPtr nativeWindowHandle, WindowGlassMaterial material, bool dark)
    {
    }
}
