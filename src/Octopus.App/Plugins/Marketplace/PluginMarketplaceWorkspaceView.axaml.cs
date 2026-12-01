using Avalonia.Controls;

namespace Octopus.App.Plugins.Marketplace;

public partial class PluginMarketplaceWorkspaceView : UserControl
{
    private double _leftInset;
    private double _rightInset;
    private bool _isSidebarCollapsed;

    public PluginMarketplaceWorkspaceView() => InitializeComponent();

    /// <summary>Room reserved on the left of the top header bar for the floating collapsed sidebar lead (traffic lights + Octopus logo).</summary>
    public double LeftInset
    {
        get => _leftInset;
        set
        {
            var clamped = Math.Max(0, value);
            if (Math.Abs(_leftInset - clamped) < 0.1) return;
            _leftInset = clamped;
            HeaderLeftSpacer.Width = clamped;
            HeaderLeftDivider.IsVisible = clamped > 0.5;
        }
    }

    /// <summary>Room reserved on the right of the top header bar for the floating TopRight controls (right panel switch and window buttons).</summary>
    public double RightInset
    {
        get => _rightInset;
        set
        {
            var clamped = Math.Max(0, value);
            if (Math.Abs(_rightInset - clamped) < 0.1) return;
            _rightInset = clamped;
            HeaderRightSpacer.Width = clamped;
        }
    }

    /// <summary>True when the left sidebar is collapsed so inline search, refresh, local install, and close buttons appear in the header.</summary>
    public bool IsSidebarCollapsed
    {
        get => _isSidebarCollapsed;
        set
        {
            if (_isSidebarCollapsed == value) return;
            _isSidebarCollapsed = value;
            CollapsedHeaderTools.IsVisible = value;
        }
    }
}
