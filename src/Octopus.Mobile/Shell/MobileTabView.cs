using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Shell;

/// <summary>Tells a kept-alive tab whether it is the visible one. One instance per tab, owned by <see cref="MainTabsPage"/>.</summary>
public sealed class MobileTabActivation
{
    public bool IsActive { get; private set; }

    public event Action? Activated;

    internal void SetActive(bool active)
    {
        if (IsActive == active) return;
        IsActive = active;
        if (active) Activated?.Invoke();
    }
}

/// <summary>
/// Base of the four bottom tabs. <see cref="MainTabsPage"/> keeps visited tabs mounted, so that switching back only has to
/// diff and lay out instead of building the whole subtree again. A hidden tab does no work: workspace events are ignored
/// while it is hidden, and it rebuilds once when it is shown again.
/// </summary>
public abstract class MobileTabView : Component
{
    private int _invalidateQueued;

    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }

    /// <summary>Null when the tab is mounted on its own; it then counts as visible.</summary>
    public MobileTabActivation? Activation { get; set; }

    protected override void OnMount()
    {
        Workspace?.Changed += OnSourceChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
        Activation?.Activated += OnTabActivated;
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnSourceChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
        Activation?.Activated -= OnTabActivated;
    }

    /// <summary>The tab became visible again after having been hidden.</summary>
    protected virtual void OnTabActivated()
    {
        if (IsMounted) Invalidate();
    }

    /// <summary>Coalesces bursts of change events from any thread into one rebuild.</summary>
    protected void OnSourceChanged()
    {
        if (Interlocked.Exchange(ref _invalidateQueued, 1) != 0) return;
        MobileUiDispatcher.Post(() =>
        {
            Volatile.Write(ref _invalidateQueued, 0);
            if (IsMounted && Activation is not { IsActive: false }) Invalidate();
        });
    }

    private void OnLanguageChanged(object? sender, string language) => OnSourceChanged();
}
