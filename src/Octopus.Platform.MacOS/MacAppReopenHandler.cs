using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Octopus.Platform.MacOS;

/// <summary>
/// Installs an Objective-C <c>applicationShouldHandleReopen:hasVisibleWindows:</c> method on the active
/// <c>NSApplication</c> delegate so clicking the Dock icon or reopening <c>Octopus.app</c> from Finder/Spotlight
/// restores the main window even when it was hidden to the menu-bar tray (or never shown due to StartInTray).
/// NativeAOT-safe (<see cref="UnmanagedCallersOnlyAttribute"/>) and never throws.
/// </summary>
public sealed unsafe class MacAppReopenHandler : IAppReopenHandler
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string ReopenSelector = "applicationShouldHandleReopen:hasVisibleWindows:";
    private const string ReopenTypeEncoding = "B@:@B";

    private static Action? s_callback;

    public IDisposable Attach(Action onReopen)
    {
        ArgumentNullException.ThrowIfNull(onReopen);

        if (!TryInstallOnAppDelegate())
        {
            return EmptyDisposable.Instance;
        }

        Volatile.Write(ref s_callback, onReopen);
        return new DetachHandle(onReopen);
    }

    private static bool TryInstallOnAppDelegate()
    {
        try
        {
            var appClass = GetClass("NSApplication");
            if (appClass == IntPtr.Zero)
            {
                return false;
            }

            var app = Send(appClass, Sel("sharedApplication"));
            if (app == IntPtr.Zero)
            {
                return false;
            }

            var appDelegate = Send(app, Sel("delegate"));
            if (appDelegate == IntPtr.Zero)
            {
                return false;
            }

            var delegateClass = ObjectGetClass(appDelegate);
            if (delegateClass == IntPtr.Zero)
            {
                return false;
            }

            var selector = Sel(ReopenSelector);
            if (selector == IntPtr.Zero)
            {
                return false;
            }

            // class_addMethod returns 1 when added and 0 when already present (e.g. second Attach call);
            // either way the selector is wired on the delegate class.
            delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, byte, byte> imp = &OnShouldHandleReopen;
            _ = ClassAddMethod(delegateClass, selector, (IntPtr)imp, ReopenTypeEncoding);
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte OnShouldHandleReopen(IntPtr self, IntPtr cmd, IntPtr app, byte hasVisibleWindows)
    {
        _ = self;
        _ = cmd;
        _ = app;

        if (hasVisibleWindows == 0)
        {
            var callback = Volatile.Read(ref s_callback);
            if (callback is not null)
            {
                try
                {
                    callback();
                }
                catch
                {
                    // Never allow a managed exception to unwind across the Objective-C runtime boundary.
                }
            }
        }

        return 1;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA2101", Justification = "ObjC runtime API takes UTF-8 C strings.")]
    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern IntPtr GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA2101", Justification = "ObjC runtime API takes UTF-8 C strings.")]
    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern IntPtr Sel([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "object_getClass")]
    private static extern IntPtr ObjectGetClass(IntPtr obj);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA2101", Justification = "ObjC runtime API takes UTF-8 C strings.")]
    [DllImport(ObjC, EntryPoint = "class_addMethod")]
    private static extern byte ClassAddMethod(IntPtr cls, IntPtr name, IntPtr imp, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    private sealed class DetachHandle(Action callback) : IDisposable
    {
        private Action? _callback = callback;

        public void Dispose()
        {
            var cb = Interlocked.Exchange(ref _callback, null);
            if (cb is not null)
            {
                _ = Interlocked.CompareExchange(ref s_callback, null, cb);
            }
        }
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();

        public void Dispose()
        {
        }
    }
}
