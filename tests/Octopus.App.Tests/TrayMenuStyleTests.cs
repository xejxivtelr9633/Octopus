using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// On Windows Avalonia draws the tray icon's menu itself, as a MenuFlyoutPresenter of MenuItems and Separators. The
/// theme is Arc, which has no template for those, so the menu came out empty (0x0) and right-click showed nothing.
/// </summary>
public class TrayMenuStyleTests
{
    [AvaloniaFact]
    public void The_tray_menus_flyout_presenter_and_its_items_have_a_size()
    {
        var first = new MenuItem { Header = "Show" };
        var second = new MenuItem { Header = "Quit" };
        var presenter = new MenuFlyoutPresenter();
        presenter.Items.Add(first);
        presenter.Items.Add(new Separator());
        presenter.Items.Add(second);
        var window = new Window { Content = presenter, SizeToContent = SizeToContent.WidthAndHeight };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.True(presenter.Bounds.Width > 0 && presenter.Bounds.Height > 0, $"presenter: {presenter.Bounds}");
        Assert.True(first.Bounds.Width > 0 && first.Bounds.Height > 0, $"first item: {first.Bounds}");
        Assert.True(second.Bounds.Top > first.Bounds.Bottom, "the separator takes room between the items");
        window.Close();
    }
}
