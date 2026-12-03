using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.App.Common;
using TKCode.Arc.Motion;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>The shared indicator timer runs only while an indicator is on screen, also when a parent hides it.</summary>
public class CalmActivityIndicatorTests
{
    [AvaloniaFact, FreshApp]
    public void AnIndicatorShownByItsParent_AnimatesOnlyWhileTheParentIsVisible()
    {
        var indicator = new CalmActivityIndicator { Width = 10, Height = 10 };
        // As in the sidebar: the Border carries IsVisible="{Binding IsWorking}", the indicator itself stays visible.
        var badge = new Border { IsVisible = false, Child = indicator };
        var window = new Window { Content = new StackPanel { Children = { badge } } };
        window.Show();
        try
        {
            Assert.Equal(ArcMotionLevel.Full, ArcMotion.GetEffectiveLevel(indicator));

            Assert.False(indicator.IsRegisteredForTests);
            badge.IsVisible = true;
            Assert.True(indicator.IsRegisteredForTests);

            // Hidden again while animating: the next tick drops it, and it waits for the parent without ticking.
            badge.IsVisible = false;
            CalmActivityIndicator.TickForTests();
            Assert.False(indicator.IsRegisteredForTests);
            badge.IsVisible = true;
            Assert.True(indicator.IsRegisteredForTests);
        }
        finally
        {
            window.Close();
        }
    }
}
