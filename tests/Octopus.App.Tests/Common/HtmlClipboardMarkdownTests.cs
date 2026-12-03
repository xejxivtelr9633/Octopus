using Octopus.App.Common;
using Xunit;

namespace Octopus.App.Tests.Common;

/// <summary>Rich-text paste: clipboard HTML becomes Markdown that keeps its links and nothing that could be markup.</summary>
public sealed class HtmlClipboardMarkdownTests
{
    [Fact]
    public void Link_becomes_a_markdown_link()
    {
        var md = HtmlClipboardMarkdown.Convert("<p>See the <a href=\"https://example.com/docs\">docs</a> for more.</p>");
        Assert.Equal("See the [docs](https://example.com/docs) for more.", md);
    }

    [Fact]
    public void Link_text_that_is_the_url_stays_a_bare_url()
    {
        // Nothing to preserve: the caller pastes the plain text as usual.
        Assert.Null(HtmlClipboardMarkdown.Convert("<a href=\"https://example.com/a\">https://example.com/a</a>"));

        // Next to a real link, the bare one is not wrapped a second time.
        var md = HtmlClipboardMarkdown.Convert(
            "<p><a href=\"https://example.com/a\">https://example.com/a</a> and <a href=\"https://example.com/b\">the b page</a></p>");
        Assert.Equal("https://example.com/a and [the b page](https://example.com/b)", md);
    }

    [Theory]
    [InlineData("https://example.com", "example.com")]
    [InlineData("https://example.com/", "https://example.com")]
    [InlineData("https://www.example.com/x", "www.example.com/x")]
    [InlineData("mailto:a@b.co", "a@b.co")]
    public void Link_text_is_the_url_ignoring_scheme_and_trailing_slash(string url, string text) =>
        Assert.True(HtmlClipboardMarkdown.TextIsUrl(text, url));

    [Fact]
    public void Layout_survives_and_styling_does_not()
    {
        const string html = """
            <html><body><!--StartFragment-->
            <h2 style="color:red">Links</h2>
            <p style="font-family:Comic Sans"><b>One</b> <i>two</i><br>three <a href="https://a.test/x" style="color:blue">a link</a></p>
            <ul><li>first <a href="https://b.test">B</a></li><li>second<ul><li>nested</li></ul></li></ul>
            <ol><li>one</li><li>two</li></ol>
            <!--EndFragment--></body></html>
            """;
        var md = HtmlClipboardMarkdown.Convert(html);
        Assert.Equal(
            "Links\n\nOne two\nthree [a link](https://a.test/x)\n\n- first [B](https://b.test)\n- second\n  - nested\n\n1. one\n2. two",
            md);
    }

    [Fact]
    public void Code_is_kept_as_code()
    {
        const string html = """
            <p>Run <code>dotnet test</code> from <a href="https://example.com/repo">the repo</a>:</p>
            <pre><code>if (a &lt; b) {
              run();
            }</code></pre>
            """;
        Assert.Equal(
            "Run `dotnet test` from [the repo](https://example.com/repo):\n\n```\nif (a < b) {\n  run();\n}\n```",
            HtmlClipboardMarkdown.Convert(html));
    }

    [Fact]
    public void Fence_is_longer_than_any_backtick_run_in_the_code()
    {
        var md = HtmlClipboardMarkdown.Convert("<a href=\"https://e.test\">x</a><pre>a ``` b</pre>");
        Assert.Equal("[x](https://e.test)\n\n````\na ``` b\n````", md);
    }

    [Fact]
    public void Windows_cf_html_header_and_mac_chrome_wrapper_are_ignored()
    {
        const string body = "<!--StartFragment-->Go <a href=\"https://example.com\">here</a><!--EndFragment-->";
        var cfHtml = "Version:0.9\r\nStartHTML:0000000105\r\nEndHTML:0000000300\r\nStartFragment:0000000141\r\nEndFragment:0000000260\r\n"
            + "<html><body>\r\n" + body + "\r\n</body></html>";
        Assert.Equal("Go [here](https://example.com)", HtmlClipboardMarkdown.Convert(cfHtml));
        Assert.Equal("Go [here](https://example.com)", HtmlClipboardMarkdown.Convert("<meta charset='utf-8'><html><body>" + body + "</body></html>"));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("jav&#x09;ascript:alert(1)")]
    [InlineData("&#106;avascript:alert(1)")]
    [InlineData("data:text/html;base64,PHNjcmlwdD4=")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/relative/path")]
    [InlineData("#anchor")]
    [InlineData("//cdn.example.com/x")]
    public void Unsafe_or_unresolvable_links_are_dropped_to_their_text(string href)
    {
        // The only link is not kept, so there is nothing to convert at all …
        Assert.Null(HtmlClipboardMarkdown.Convert($"<a href=\"{href}\">click me</a>"));

        // … and next to a good link the bad one is plain text, never a Markdown destination.
        var md = HtmlClipboardMarkdown.Convert($"<a href=\"{href}\">click me</a> <a href=\"https://ok.test\">fine</a>");
        Assert.Equal("click me [fine](https://ok.test)", md);
    }

    [Fact]
    public void Markup_never_reaches_the_output()
    {
        const string html = """
            <script>alert('x')</script><style>a{color:red}</style>
            <p onclick="steal()">Hello <img src="x" onerror="alert(1)"> <a href="https://e.test" onmouseover="bad()">world</a></p>
            <iframe src="https://evil.test"></iframe><svg><text>vector</text></svg>
            <p>&lt;script&gt;alert(1)&lt;/script&gt; and &lt;img src=x onerror=alert(1)&gt;</p>
            """;
        var md = HtmlClipboardMarkdown.Convert(html)!;
        Assert.Equal("Hello [world](https://e.test)\n\n\\<script>alert(1)\\</script> and \\<img src=x onerror=alert(1)>", md);
        Assert.DoesNotContain("onclick", md);
        Assert.DoesNotContain("steal", md);
        Assert.DoesNotContain("evil.test", md);
        Assert.DoesNotContain("vector", md);
    }

    [Fact]
    public void Link_text_and_url_cannot_break_out_of_the_markdown_link()
    {
        var md = HtmlClipboardMarkdown.Convert(
            "<a href=\"https://e.test/a b(c)\">[x] \\ <b>y</b>\nz</a>");
        Assert.Equal("[\\[x\\] \\\\ y z](https://e.test/a%20b%28c%29)", md);

        // A quote or angle bracket in the URL is encoded too, so it cannot start a title or an autolink.
        Assert.Equal("[t](https://e.test/%22%3Ex)", HtmlClipboardMarkdown.Convert("<a href='https://e.test/\">x'>t</a>"));
    }

    [Fact]
    public void Image_only_link_uses_the_alt_text_or_the_bare_url()
    {
        Assert.Equal("[logo](https://e.test)", HtmlClipboardMarkdown.Convert("<a href=\"https://e.test\"><img src=\"l.png\" alt=\"logo\"></a>"));
        Assert.Equal("[logo](https://e.test) https://f.test", HtmlClipboardMarkdown.Convert(
            "<a href=\"https://e.test\"><img src=\"l.png\" alt=\"logo\"></a> <a href=\"https://f.test\"><img src=\"m.png\"></a>"));
    }

    [Fact]
    public void Spaces_around_link_text_stay_in_the_sentence()
    {
        Assert.Equal("see [a link](https://e.test) now", HtmlClipboardMarkdown.Convert("see <a href=\"https://e.test\"> a link </a>now"));
    }

    [Fact]
    public void Nested_and_unclosed_markup_is_tolerated()
    {
        Assert.Equal("[outer inner](https://e.test)", HtmlClipboardMarkdown.Convert(
            "<a href=\"https://e.test\">outer <a href=\"https://other.test\">inner</a></a>"));
        Assert.Equal("[never closed](https://e.test)", HtmlClipboardMarkdown.Convert("<div><a href=\"https://e.test\">never closed"));
        Assert.Equal("[x](https://e.test) a < b", HtmlClipboardMarkdown.Convert("<a href=\"https://e.test\">x</a> a < b"));
        Assert.Equal("[x](https://e.test)", HtmlClipboardMarkdown.Convert("<a href=\"https://e.test\">x</a><!-- <a href=\"https://c.test\">c</a> --><![CDATA[ junk ]]>"));
    }

    [Fact]
    public void Nothing_to_convert_returns_null()
    {
        Assert.Null(HtmlClipboardMarkdown.Convert(null));
        Assert.Null(HtmlClipboardMarkdown.Convert(""));
        Assert.Null(HtmlClipboardMarkdown.Convert("   "));
        Assert.Null(HtmlClipboardMarkdown.Convert("<p>No links, <b>just</b> style.</p>"));
        Assert.Null(HtmlClipboardMarkdown.Convert(new string('x', HtmlClipboardMarkdown.MaxHtmlChars + 1)));
    }

    [Fact]
    public void Huge_and_deeply_nested_input_does_not_blow_the_stack_and_stays_plain()
    {
        var deep = string.Concat(Enumerable.Repeat("<div><ul><li><a href=\"https://e.test\">", 20_000)) + "x";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(HtmlClipboardMarkdown.Convert(deep)); // too deep for a list: paste the plain text instead
        Assert.InRange(watch.ElapsedMilliseconds, 0, 2000);
    }

    [Fact]
    public void Deeply_nested_lists_are_rejected_before_their_indentation_can_explode()
    {
        // Reviewer probe: ~8k characters of nested lists used to expand to ~1M characters of indentation.
        var probe = string.Concat(Enumerable.Repeat("<ul><li>", 1000)) + "<a href=\"https://e.test\">deep link</a>";
        Assert.True(probe.Length < 9_000);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(HtmlClipboardMarkdown.Convert(probe));
        Assert.InRange(watch.ElapsedMilliseconds, 0, 2000);

        // The deepest list that is still converted costs a few dozen spaces per line, not thousands.
        var atLimit = string.Concat(Enumerable.Repeat("<ul><li>", HtmlClipboardMarkdown.MaxListDepth)) + "<a href=\"https://e.test\">deep link</a>";
        var md = HtmlClipboardMarkdown.Convert(atLimit);
        Assert.NotNull(md);
        Assert.InRange(md.Length, 0, 2000);
        Assert.Contains("[deep link](https://e.test)", md);

        var overLimit = string.Concat(Enumerable.Repeat("<ul><li>", HtmlClipboardMarkdown.MaxListDepth + 1)) + "<a href=\"https://e.test\">deep link</a>";
        Assert.Null(HtmlClipboardMarkdown.Convert(overLimit));
    }

    [Fact]
    public void Ordinary_nested_lists_keep_their_indentation()
    {
        var md = HtmlClipboardMarkdown.Convert("<ul><li>a<ul><li><a href=\"https://e.test\">b</a></li></ul></li></ul>");
        Assert.Equal("- a\n  - [b](https://e.test)", md);
    }

    [Fact]
    public void Output_larger_than_the_cap_falls_back_to_plain_text()
    {
        var block = "<p><a href=\"https://e.test\">" + new string('x', 100) + "</a></p>";
        var repeats = HtmlClipboardMarkdown.MaxOutputChars / 100 + 100;
        var html = string.Concat(Enumerable.Repeat(block, repeats));
        Assert.True(html.Length <= HtmlClipboardMarkdown.MaxHtmlChars, "the input itself is within the input cap");
        Assert.Null(HtmlClipboardMarkdown.Convert(html));

        // Half of it is fine.
        Assert.NotNull(HtmlClipboardMarkdown.Convert(string.Concat(Enumerable.Repeat(block, repeats / 4))));
    }

    [Fact]
    public void Deeply_nested_code_and_many_line_breaks_stay_linear()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var code = "<a href=\"https://e.test\">l</a>" + string.Concat(Enumerable.Repeat("<code>", 100_000)) + new string('x', 400_000);
        Assert.Null(HtmlClipboardMarkdown.Convert(code));

        var breaks = "<a href=\"https://e.test\">l</a>" + string.Concat(Enumerable.Repeat("<br><br><p>", 80_000));
        Assert.True(breaks.Length < HtmlClipboardMarkdown.MaxHtmlChars);
        HtmlClipboardMarkdown.Convert(breaks);
        Assert.InRange(watch.ElapsedMilliseconds, 0, 5000);
    }

    [Fact]
    public void Conversion_can_be_cancelled()
    {
        var html = string.Concat(Enumerable.Repeat("<a href=\"https://e.test\">x</a> ", 20_000));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => HtmlClipboardMarkdown.ConvertCancellable(html, cts.Token));
    }

    // ---- CF_HTML: only the copied fragment is converted ----

    private const string Outside = "<a href=\"https://outside.test/before\">before</a>";
    private const string OutsideAfter = "<a href=\"https://outside.test/after\">after</a>";

    [Fact]
    public void Cf_html_offsets_select_the_fragment_when_the_markers_are_missing()
    {
        var cf = CfHtml(prefix: "<html><body>" + Outside + "<div>", fragment: "Go <a href=\"https://example.com\">here</a>", suffix: "</div>" + OutsideAfter + "</body></html>");
        Assert.Equal("Go [here](https://example.com)", HtmlClipboardMarkdown.Convert(System.Text.Encoding.UTF8.GetString(cf)));
        Assert.Equal("Go [here](https://example.com)", ComposerRichPaste.ConvertClipboardValue(cf));
    }

    [Fact]
    public void Cf_html_offsets_count_bytes_not_characters()
    {
        // CJK text before the fragment makes every byte offset larger than its character index.
        var cf = CfHtml(prefix: "<html><body><p>中文前缀 " + Outside + "</p><div>", fragment: "试试 <a href=\"https://example.com\">这里</a> 吧", suffix: "</div><p>后缀 " + OutsideAfter + "</p></body></html>");
        Assert.Equal("试试 [这里](https://example.com) 吧", ComposerRichPaste.ConvertClipboardValue(cf));
        Assert.Equal("试试 [这里](https://example.com) 吧", HtmlClipboardMarkdown.Convert(System.Text.Encoding.UTF8.GetString(cf)));
    }

    [Fact]
    public void Cf_html_in_the_ansi_code_page_is_cut_on_the_original_bytes()
    {
        var latin1 = System.Text.Encoding.Latin1;
        var cf = CfHtml(latin1, prefix: "<html><body><p>caf\u00E9 " + Outside + "</p><div>", fragment: "r\u00E9sum\u00E9 <a href=\"https://example.com\">ici</a>", suffix: "</div></body></html>");
        Assert.Throws<System.Text.DecoderFallbackException>(() => new System.Text.UTF8Encoding(false, true).GetString(cf));

        Assert.Equal("r\u00E9sum\u00E9 [ici](https://example.com)", ComposerRichPaste.ConvertClipboardValue(cf, bytes => latin1.GetString(bytes)));
    }

    [Fact]
    public void Cf_html_whose_selection_cannot_be_determined_is_not_pasted_as_a_whole_page()
    {
        var good = CfHtml(prefix: "<html><body>" + Outside + "<div>", fragment: "x <a href=\"https://example.com\">y</a>", suffix: "</div></body></html>");
        var text = System.Text.Encoding.UTF8.GetString(good);

        // Offsets past the end, reversed, zero, missing, or not at a tag boundary — and no markers to fall back on.
        foreach (var header in new[]
        {
            "StartFragment:0000009999\r\nEndFragment:0000009999\r\n",
            "StartFragment:0000000200\r\nEndFragment:0000000100\r\n",
            "StartFragment:0000000000\r\nEndFragment:0000000000\r\n",
            "StartHTML:0000000000\r\n",
            "StartFragment:abc\r\nEndFragment:def\r\n",
        })
        {
            var bad = System.Text.Encoding.UTF8.GetBytes("Version:0.9\r\n" + header + text[text.IndexOf("<html>", StringComparison.Ordinal)..]);
            Assert.Null(ComposerRichPaste.ConvertClipboardValue(bad));
            Assert.Null(HtmlClipboardMarkdown.Convert(System.Text.Encoding.UTF8.GetString(bad)));
        }

        // Offsets that land in the middle of a multibyte character are refused too.
        var cjk = CfHtml(prefix: "<html><body>中" + Outside + "<div>", fragment: "文 <a href=\"https://example.com\">z</a>", suffix: "</div></body></html>");
        var shifted = ShiftOffsets(cjk, startBy: 1);
        Assert.Null(ComposerRichPaste.ConvertClipboardValue(shifted));
    }

    [Fact]
    public void Cf_html_markers_still_win_when_the_offsets_are_unusable()
    {
        var html = "<html><body>" + Outside + "<!--StartFragment-->Go <a href=\"https://example.com\">here</a><!--EndFragment-->" + OutsideAfter + "</body></html>";
        var cf = System.Text.Encoding.UTF8.GetBytes("Version:0.9\r\nStartFragment:0000000001\r\nEndFragment:0000000002\r\n" + html);
        Assert.Equal("Go [here](https://example.com)", ComposerRichPaste.ConvertClipboardValue(cf));
    }

    [Fact]
    public void Non_cf_html_is_still_converted_whole_and_cut_at_markers_when_there_are_any()
    {
        Assert.Equal("[x](https://e.test)", ComposerRichPaste.ConvertClipboardValue("<a href=\"https://e.test\">x</a>"));
        Assert.Equal("[x](https://e.test)", ComposerRichPaste.ConvertClipboardValue(System.Text.Encoding.UTF8.GetBytes("<a href=\"https://e.test\">x</a>")));
        Assert.Equal("[x](https://e.test)", ComposerRichPaste.ConvertClipboardValue(
            "<html>" + Outside + "<!--StartFragment--><a href=\"https://e.test\">x</a><!--EndFragment-->" + OutsideAfter));
    }

    [Fact]
    public void Oversized_clipboard_bytes_are_not_decoded()
    {
        Assert.Null(ComposerRichPaste.ConvertClipboardValue(new byte[HtmlClipboardMarkdown.MaxHtmlChars * 4 + 1]));
    }

    /// <summary>A CF_HTML payload whose header offsets are exact byte positions of <paramref name="fragment"/> (no fragment markers).</summary>
    private static byte[] CfHtml(string prefix, string fragment, string suffix) => CfHtml(System.Text.Encoding.UTF8, prefix, fragment, suffix);

    private static byte[] CfHtml(System.Text.Encoding encoding, string prefix, string fragment, string suffix)
    {
        string Header(int start, int end) =>
            $"Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{0:D10}\r\nStartFragment:{start:D10}\r\nEndFragment:{end:D10}\r\n";
        var headerLength = Header(0, 0).Length; // fixed width
        var prefixBytes = encoding.GetBytes(prefix);
        var fragmentBytes = encoding.GetBytes(fragment);
        var start = headerLength + prefixBytes.Length;
        return
        [
            .. System.Text.Encoding.ASCII.GetBytes(Header(start, start + fragmentBytes.Length)),
            .. prefixBytes,
            .. fragmentBytes,
            .. encoding.GetBytes(suffix),
        ];
    }

    private static byte[] ShiftOffsets(byte[] cfHtml, int startBy)
    {
        var text = System.Text.Encoding.Latin1.GetString(cfHtml);
        var at = text.IndexOf("StartFragment:", StringComparison.Ordinal) + "StartFragment:".Length;
        var value = int.Parse(text.AsSpan(at, 10)) + startBy;
        return [.. cfHtml[..at], .. System.Text.Encoding.ASCII.GetBytes(value.ToString("D10")), .. cfHtml[(at + 10)..]];
    }

    [Theory]
    [InlineData("https://e.test/path?q=1&r=2#frag", "https://e.test/path?q=1&r=2#frag")]
    [InlineData("  https://e.test\t/x\n  ", "https://e.test/x")]
    [InlineData("MAILTO:me@e.test", "MAILTO:me@e.test")]
    [InlineData("ftp://e.test/x", null)]
    [InlineData("http:///x", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void SanitizeUrl_allows_http_https_and_mailto_only(string? href, string? expected) =>
        Assert.Equal(expected, HtmlClipboardMarkdown.SanitizeUrl(href));
}
