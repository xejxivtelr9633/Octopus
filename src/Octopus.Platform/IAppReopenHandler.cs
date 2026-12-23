namespace Octopus.Platform;

/// <summary>
/// Hooks platform-native application reopen events (for example, macOS Dock icon clicks or Finder/Spotlight
/// relaunches while all windows are hidden in the system tray). Never throws.
/// </summary>
public interface IAppReopenHandler
{
    /// <summary>
    /// Attaches a callback invoked when the operating system asks the running application to reopen with no
    /// visible windows. Disposing the returned handle detaches the callback.
    /// </summary>
    IDisposable Attach(Action onReopen);
}

/// <summary>No-op fallback for platforms without an OS reopen delegate and for headless tests.</summary>
public sealed class NoAppReopenHandler : IAppReopenHandler
{
    public IDisposable Attach(Action onReopen) => EmptyDisposable.Instance;

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();

        public void Dispose()
        {
        }
    }
}
