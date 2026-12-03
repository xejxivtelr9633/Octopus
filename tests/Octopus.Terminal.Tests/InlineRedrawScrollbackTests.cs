using System.Text;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.Terminal.Tests;

/// <summary>
/// An inline TUI (Claude Code, Ink) whose output is taller than the screen clears it and writes the whole conversation
/// again on every frame. Over any number of frames, and any resize between them, the screen and the scrollback together
/// must still hold every line once, with a scrollbar to reach them (issue #157).
/// </summary>
public class InlineRedrawScrollbackTests
{
    private static string Conversation(int lines) =>
        string.Concat(Enumerable.Range(1, lines).Select(i => $"msg-{i:D3}\r\n")) + "> prompt";

    private static string Redraw(int lines) => "\u001b[2J\u001b[3J\u001b[H" + Conversation(lines);

    private static void AssertComplete(TerminalCore core, int lines)
    {
        var text = core.FormatPlainText();
        for (var i = 1; i <= lines; i++)
        {
            Assert.Equal(1, text.Split($"msg-{i:D3}").Length - 1);
        }
        var scroll = core.CaptureFrame(force: true)!.Scrollbar;
        Assert.True(scroll.Total > scroll.Length, "there is history to scroll to");
        Assert.Equal(scroll.Total - scroll.Length, scroll.Offset);
    }

    [Fact]
    public void Redraws_taller_than_the_screen_keep_every_line_and_the_scrollbar()
    {
        using var core = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(100, 30, 0, 0)) { ScrollbackMaxLines = 10_000 });
        core.Write(Encoding.UTF8.GetBytes(Conversation(60)));
        AssertComplete(core, 60);
        for (var n = 61; n <= 150; n++)
        {
            core.Write(Encoding.UTF8.GetBytes(Redraw(n)));
        }
        AssertComplete(core, 150);
    }

    [Theory]
    [InlineData(120, 40)]
    [InlineData(60, 20)]
    [InlineData(100, 30)]
    public void A_resize_between_redraws_loses_no_line(int columns, int rows)
    {
        using var core = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(100, 30, 0, 0)) { ScrollbackMaxLines = 10_000 });
        core.Write(Encoding.UTF8.GetBytes(Redraw(100)));
        core.Resize(new TerminalSize(columns, rows, 0, 0));
        // The program answers the resize by drawing again, as its process got the new size.
        core.Write(Encoding.UTF8.GetBytes(Redraw(110)));
        AssertComplete(core, 110);
    }
}
