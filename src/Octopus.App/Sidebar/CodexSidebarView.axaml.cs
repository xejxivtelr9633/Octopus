using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Sidebar;

public partial class CodexSidebarView : UserControl
{
    private CodexSidebarViewModel? _vm;

    public CodexSidebarView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _vm?.CloseProjectPopoverRequested -= OnClosePopoverRequested;
        _vm = DataContext as CodexSidebarViewModel;
        _vm?.CloseProjectPopoverRequested += OnClosePopoverRequested;
    }

    private void OnClosePopoverRequested(object? sender, EventArgs e) => ProjectActionPopover.Close();

    private void OnProjectMoreClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: CodexProjectNodeViewModel node } anchor && _vm is not null)
        {
            _vm.PrepareProjectPopover(node);
            ProjectActionPopover.ShowAt(anchor);
        }
    }

    private void OnPluginSectionAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not ContentControl { Tag: string sectionId } holder || Design.IsDesignMode) return;
        if (holder.Content is PluginSidebarSurfaceHost existing)
        {
            existing.SetSurfaceVisible(true);
            return;
        }
        var workbench = AppHost.Get<PluginWorkbench>();
        var sidebar = AppHost.Get<PluginSidebarService>();
        var projects = AppHost.Get<IPluginProjectContext>();
        var host = new PluginSidebarSurfaceHost("sidebarSection", sectionId, workbench, sidebar, projects);
        holder.Content = host;
        host.SetSurfaceVisible(true);
    }

    private void OnPluginSectionDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is ContentControl { Content: PluginSidebarSurfaceHost host } holder)
        {
            host.SetSurfaceVisible(false);
            host.Dispose();
            holder.Content = null;
        }
    }
}
