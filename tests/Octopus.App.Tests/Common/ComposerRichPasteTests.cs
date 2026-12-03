using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Octopus.App.Common;
using Xunit;

namespace Octopus.App.Tests.Common;

/// <summary>The composer's paste: links in clipboard HTML survive as Markdown; plain text and Ctrl/Cmd+Shift+V paste as before.</summary>
public sealed class ComposerRichPasteTests
{
    private const string Html = "<!--StartFragment-->Read <a href=\"https://example.com/guide\">the guide</a> first<!--EndFragment-->";
    private static readonly DataFormat<string> HtmlFormat = DataFormat.CreateStringPlatformFormat("text/html");

    [AvaloniaFact]
    public async Task Pasting_html_with_a_link_inserts_markdown_at_the_selection()
    {
        var (window, box, _) = Create("A B");
        try
        {
            await SetClipboardAsync(window, "Read the guide first", Html);
            box.SelectionStart = 1;
            box.SelectionEnd = 2; // the space between A and B is replaced
            box.Paste();
            await WaitForTextAsync(box, "A B", unchanged: false);

            Assert.Equal("ARead [the guide](https://example.com/guide) firstB", box.Text);
            Assert.Equal("ARead [the guide](https://example.com/guide) first".Length, box.CaretIndex);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Plain_text_clipboard_pastes_exactly_as_before()
    {
        var (window, box, _) = Create("");
        try
        {
            await SetClipboardAsync(window, "just *plain* text", html: null);
            box.Paste();
            await WaitForTextAsync(box, "just *plain* text");
            Assert.Equal("just *plain* text", box.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Html_without_a_link_falls_back_to_the_plain_text()
    {
        var (window, box, _) = Create("");
        try
        {
            await SetClipboardAsync(window, "bold words", "<b>bold</b> words");
            box.Paste();
            await WaitForTextAsync(box, "bold words");
            Assert.Equal("bold words", box.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Plain_paste_ignores_the_html()
    {
        var (window, box, paste) = Create("");
        try
        {
            await SetClipboardAsync(window, "Read the guide first", Html);
            paste.PastePlain();
            await WaitForTextAsync(box, "Read the guide first");
            Assert.Equal("Read the guide first", box.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Unsafe_link_html_never_becomes_markdown()
    {
        var (window, box, _) = Create("");
        try
        {
            await SetClipboardAsync(window, "click me", "<a href=\"javascript:alert(1)\">click me</a><script>alert(2)</script>");
            box.Paste();
            await WaitForTextAsync(box, "click me");
            Assert.Equal("click me", box.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Pathologically_nested_html_pastes_the_plain_text_and_keeps_the_ui_responsive()
    {
        var (window, box, _) = Create("");
        try
        {
            var deep = string.Concat(Enumerable.Repeat("<ul><li>", 4000)) + "<a href=\"https://e.test\">deep</a>";
            await SetClipboardAsync(window, "deep", deep);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            box.Paste();
            await WaitForTextAsync(box, "deep");

            Assert.Equal("deep", box.Text);
            Assert.InRange(watch.ElapsedMilliseconds, 0, 3000);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Cf_html_bytes_without_markers_paste_only_the_copied_fragment()
    {
        var (window, box, _) = Create("");
        try
        {
            var prefix = "<html><body><a href=\"https://outside.test\">outside</a><div>";
            var fragment = "Go <a href=\"https://example.com\">here</a>";
            const string suffix = "</div></body></html>";
            var headerLength = "Version:0.9\r\nStartHTML:0000000000\r\nEndHTML:0000000000\r\nStartFragment:0000000000\r\nEndFragment:0000000000\r\n".Length;
            var start = headerLength + prefix.Length;
            var cf = System.Text.Encoding.UTF8.GetBytes(
                $"Version:0.9\r\nStartHTML:0000000000\r\nEndHTML:0000000000\r\nStartFragment:{start:D10}\r\nEndFragment:{start + fragment.Length:D10}\r\n{prefix}{fragment}{suffix}");

            Assert.Equal("Go [here](https://example.com)", ComposerRichPaste.ConvertClipboardValue(cf));
            await SetClipboardAsync(window, "Go here", System.Text.Encoding.UTF8.GetString(cf));
            box.Paste();
            await WaitForTextAsync(box, "", unchanged: false);
            Assert.Equal("Go [here](https://example.com)", box.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("text/html", true)]
    [InlineData("public.html", true)]
    [InlineData("HTML Format", true)]
    [InlineData("text/plain", false)]
    [InlineData("public.rtf", false)]
    public void Html_is_recognised_by_its_platform_name(string identifier, bool expected) =>
        Assert.Equal(expected, ComposerRichPaste.IsHtmlFormat(DataFormat.CreateStringPlatformFormat(identifier)));

    [Fact]
    public void Clipboard_bytes_decode_as_utf8_or_bom_marked_utf16()
    {
        Assert.Equal("héllo <a>", ComposerRichPaste.DecodeClipboardValue("héllo <a>"));
        Assert.Equal("héllo", ComposerRichPaste.DecodeClipboardValue(System.Text.Encoding.UTF8.GetBytes("héllo\0")));
        Assert.Equal("héllo", ComposerRichPaste.DecodeClipboardValue(Utf16(System.Text.Encoding.Unicode, "héllo")));
        Assert.Equal("héllo", ComposerRichPaste.DecodeClipboardValue(Utf16(System.Text.Encoding.BigEndianUnicode, "héllo")));
        Assert.Equal("a 页面", ComposerRichPaste.DecodeClipboardValue(System.Text.Encoding.UTF8.GetBytes("a 页面")));
        Assert.Null(ComposerRichPaste.DecodeClipboardValue(42));
        Assert.Null(ComposerRichPaste.DecodeClipboardValue(null));
    }

    [Fact]
    public void Clipboard_bytes_that_are_not_utf8_are_read_in_the_ansi_code_page_not_as_replacement_characters()
    {
        // Some older Windows programs write CF_HTML in the system ANSI code page; 0xE9 on its own is not valid UTF-8.
        byte[] latin1 = [.. System.Text.Encoding.ASCII.GetBytes("caf"), 0xE9];
        Assert.Equal("café", ComposerRichPaste.DecodeClipboardValue(latin1, bytes => System.Text.Encoding.Latin1.GetString(bytes)));

        // With no ANSI decoder available the text is still returned (lossy), never thrown.
        Assert.Equal("caf\uFFFD", ComposerRichPaste.DecodeClipboardValue(latin1, _ => null));
        // Valid UTF-8 never goes through the ANSI decoder.
        Assert.Equal("café", ComposerRichPaste.DecodeClipboardValue(System.Text.Encoding.UTF8.GetBytes("café"), _ => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData(Key.V, KeyModifiers.Control | KeyModifiers.Shift, true)]
    [InlineData(Key.V, KeyModifiers.Meta | KeyModifiers.Shift, true)]
    [InlineData(Key.V, KeyModifiers.Control, false)]
    [InlineData(Key.V, KeyModifiers.Meta, false)]
    [InlineData(Key.V, KeyModifiers.Shift, false)]
    [InlineData(Key.C, KeyModifiers.Control | KeyModifiers.Shift, false)]
    public void Plain_paste_gesture_is_the_paste_shortcut_with_shift(Key key, KeyModifiers modifiers, bool expectedOnItsPlatform)
    {
        var onThisPlatform = OperatingSystem.IsMacOS() ? modifiers.HasFlag(KeyModifiers.Meta) : modifiers.HasFlag(KeyModifiers.Control);
        Assert.Equal(expectedOnItsPlatform && onThisPlatform, ComposerRichPaste.IsPlainPasteGesture(key, modifiers));
    }

    private static byte[] Utf16(System.Text.Encoding encoding, string text) => [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];

    private static (Window Window, TextBox Box, ComposerRichPaste Paste) Create(string text)
    {
        var box = new TextBox { AcceptsReturn = true, Text = text };
        var window = new Window { Content = box };
        window.Show();
        box.Focus();
        var paste = new ComposerRichPaste(box);
        return (window, box, paste);
    }

    private static async Task SetClipboardAsync(Window window, string text, string? html)
    {
        var clipboard = window.Clipboard ?? throw new InvalidOperationException("The headless window has no clipboard.");
        var item = new DataTransferItem();
        item.Set(DataFormat.Text, text);
        if (html is not null) item.Set(HtmlFormat, html);
        var data = new DataTransfer();
        data.Add(item);
        await clipboard.SetDataAsync(data);
    }

    private static async Task WaitForTextAsync(TextBox box, string expectedOrInitial, bool unchanged = true, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            var text = box.Text ?? "";
            if (unchanged ? text == expectedOrInitial : text != expectedOrInitial) return;
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
    }
}
