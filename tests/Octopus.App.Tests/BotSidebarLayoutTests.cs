using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotSidebarLayoutTests
{
    [AvaloniaTheory]
    [InlineData(360, "\u4e3b\u7ba1")]
    [InlineData(220, "A long bot name that must fit inside a narrow sidebar")]
    public void Bot_header_keeps_name_to_the_right_of_avatar(int width, string name)
    {
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest(name, "claude", "#3377bb", "blank", null));
        var panel = AppHost.Get<BotPanelViewModel>();
        var view = new BotPanelView { DataContext = panel };
        var window = new Window { Width = width, Height = 600, Content = view };
        try
        {
            panel.Rebuild();
            window.Show();
            Frames.Pump();

            var button = Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                b => b.Classes.Contains("row") && AutomationProperties.GetName(b) == name);
            var content = Assert.IsType<Grid>(button.Content);
            var avatar = Assert.Single(content.Children.OfType<Grid>(), grid => grid.Width == 22);
            var label = Assert.Single(content.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == name);
            var avatarRight = avatar.TranslatePoint(new Point(avatar.Bounds.Width, 0), content)!.Value.X;
            var labelLeft = label.TranslatePoint(default, content)!.Value.X;
            Assert.True(label.Bounds.Width > 0, "The bot name must have space to render.");
            Assert.True(labelLeft > avatarRight, "The bot name must not overlap the avatar.");
            Assert.True(labelLeft + label.Bounds.Width <= content.Bounds.Width + 1,
                "The bot name must fit inside the row.");
        }
        finally
        {
            window.Close();
            bots.DeleteBot(bot.Id);
        }
    }
}
