using System.Runtime.InteropServices;

namespace Octopus.Platform.MacOS;

/// <summary>
/// Fine-tunes macOS behind-window vibrancy (<c>NSVisualEffectView</c> / macOS 26+ <c>NSGlassEffectView</c> material,
/// clear window backing, appearance, and active-window breathing) and reads <c>NSWorkspace</c> Reduce Transparency /
/// Reduce Motion accessibility flags through the Objective-C runtime. Safe on all macOS versions; never throws.
/// </summary>
public sealed class MacWindowGlass : IWindowGlass
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    // NSVisualEffectMaterial constants (AppKit)
    private const nint MaterialSidebar = 7;
    private const nint MaterialHudWindow = 13;
    private const nint MaterialUnderWindowBackground = 21;

    // NSVisualEffectBlendingModeBehindWindow = 0, NSVisualEffectStateFollowsWindowActiveState = 0
    private const nint BlendingBehindWindow = 0;
    private const nint StateFollowsWindowActiveState = 0;

    public PlatformAccessibilityState GetAccessibilityState()
    {
        try
        {
            var workspaceClass = GetClass("NSWorkspace");
            if (workspaceClass == IntPtr.Zero) return PlatformAccessibilityState.Default;
            var workspace = Send(workspaceClass, Sel("sharedWorkspace"));
            if (workspace == IntPtr.Zero) return PlatformAccessibilityState.Default;

            var reduceTransparency = SendBool(workspace, Sel("accessibilityDisplayShouldReduceTransparency")) != 0;
            var reduceMotion = SendBool(workspace, Sel("accessibilityDisplayShouldReduceMotion")) != 0;
            return new PlatformAccessibilityState(reduceTransparency, reduceMotion);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return PlatformAccessibilityState.Default;
        }
    }

    public void Apply(IntPtr nativeWindowHandle, WindowGlassMaterial material, bool dark)
    {
        if (nativeWindowHandle == IntPtr.Zero) return;
        try
        {
            var nsWindow = ResolveNSWindow(nativeWindowHandle);
            if (nsWindow == IntPtr.Zero) return;

            var contentView = Send(nsWindow, Sel("contentView"));
            if (contentView == IntPtr.Zero) return;

            if (material == WindowGlassMaterial.None)
            {
                Send(nsWindow, Sel("setAppearance:"), IntPtr.Zero);
                SendBoolArg(nsWindow, Sel("setOpaque:"), 1);
                return;
            }

            // Ensure clear window backing so behind-window vibrancy & Liquid Glass shine cleanly through transparent zones.
            SendBoolArg(nsWindow, Sel("setOpaque:"), 0);
            var nsColorClass = GetClass("NSColor");
            if (nsColorClass != IntPtr.Zero)
            {
                var clearColor = Send(nsColorClass, Sel("clearColor"));
                if (clearColor != IntPtr.Zero)
                {
                    Send(nsWindow, Sel("setBackgroundColor:"), clearColor);
                }
            }

            // Keep macOS vibrancy tint aligned with Octopus's active Light/Dark theme even when overridden from OS mode.
            var appearanceName = dark ? "NSAppearanceNameVibrantDark" : "NSAppearanceNameVibrantLight";
            var nsName = CreateNSString(appearanceName);
            if (nsName != IntPtr.Zero)
            {
                var appearance = Send(GetClass("NSAppearance"), Sel("appearanceNamed:"), nsName);
                if (appearance != IntPtr.Zero)
                {
                    Send(nsWindow, Sel("setAppearance:"), appearance);
                }
            }

            var rootView = Send(contentView, Sel("superview"));
            var effectView = FindViewOfClassRecursive(rootView != IntPtr.Zero ? rootView : contentView, "NSVisualEffectView", maxDepth: 6);
            if (effectView == IntPtr.Zero) return;

            var appKitMaterial = material switch
            {
                WindowGlassMaterial.Sidebar => MaterialSidebar,
                WindowGlassMaterial.Hud => MaterialHudWindow,
                WindowGlassMaterial.UnderWindow => MaterialUnderWindowBackground,
                // Liquid Glass: crisp bright crystal sidebar vibrancy in light mode, rich obsidian HUD depth in dark mode.
                WindowGlassMaterial.Liquid => dark ? MaterialHudWindow : MaterialSidebar,
                _ => MaterialUnderWindowBackground,
            };

            SendInt(effectView, Sel("setMaterial:"), appKitMaterial);
            SendInt(effectView, Sel("setBlendingMode:"), BlendingBehindWindow);
            SendInt(effectView, Sel("setState:"), StateFollowsWindowActiveState);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // Non-macOS or unavailable AppKit runtime: Avalonia's own TransparencyLevelHint fallback remains active.
        }
    }

    private static IntPtr ResolveNSWindow(IntPtr handle)
    {
        var windowClass = GetClass("NSWindow");
        if (windowClass != IntPtr.Zero && SendBool(handle, Sel("isKindOfClass:"), windowClass) != 0)
        {
            return handle;
        }
        var viewClass = GetClass("NSView");
        if (viewClass != IntPtr.Zero && SendBool(handle, Sel("isKindOfClass:"), viewClass) != 0)
        {
            return Send(handle, Sel("window"));
        }
        return IntPtr.Zero;
    }

    private static IntPtr FindViewOfClassRecursive(IntPtr view, string className, int maxDepth)
    {
        if (view == IntPtr.Zero || maxDepth < 0) return IntPtr.Zero;
        var targetClass = GetClass(className);
        if (targetClass == IntPtr.Zero) return IntPtr.Zero;
        if (SendBool(view, Sel("isKindOfClass:"), targetClass) != 0) return view;
        if (maxDepth == 0) return IntPtr.Zero;

        var subviews = Send(view, Sel("subviews"));
        if (subviews == IntPtr.Zero) return IntPtr.Zero;
        var count = (int)SendNuint(subviews, Sel("count"));
        for (var i = 0; i < count; i++)
        {
            var child = SendIndex(subviews, Sel("objectAtIndex:"), (nuint)i);
            var found = FindViewOfClassRecursive(child, className, maxDepth - 1);
            if (found != IntPtr.Zero) return found;
        }
        return IntPtr.Zero;
    }

    private static IntPtr CreateNSString(string value)
    {
        var nsStringClass = GetClass("NSString");
        if (nsStringClass == IntPtr.Zero) return IntPtr.Zero;
        return SendUtf8(nsStringClass, Sel("stringWithUTF8String:"), value);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA2101", Justification = "Unix C API taking UTF-8; marshalled explicitly as LPUTF8Str.")]
    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern IntPtr GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA2101", Justification = "Unix C API taking UTF-8; marshalled explicitly as LPUTF8Str.")]
    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern IntPtr Sel([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr argument);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendInt(IntPtr receiver, IntPtr selector, nint argument);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendBoolArg(IntPtr receiver, IntPtr selector, byte argument);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nuint SendNuint(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendIndex(IntPtr receiver, IntPtr selector, nuint index);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern byte SendBool(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern byte SendBool(IntPtr receiver, IntPtr selector, IntPtr argument);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA2101", Justification = "Objective-C stringWithUTF8String: takes UTF-8 C string.")]
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendUtf8(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
}
