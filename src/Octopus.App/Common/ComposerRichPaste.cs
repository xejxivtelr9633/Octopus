using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Octopus.App.Common;

/// <summary>
/// Makes a composer <see cref="TextBox"/> keep the links of rich text pasted into it: when the clipboard carries HTML with
/// links, the paste inserts Markdown (<c>[text](url)</c>) instead of the flattened plain text. Everything else is left to the
/// text box's own paste, so a plain-text clipboard, an image, or a platform that offers no HTML behaves exactly as before.
/// <see cref="PastePlain"/> is the escape hatch (Ctrl/Cmd+Shift+V).
/// </summary>
public sealed class ComposerRichPaste
{
    private static readonly TimeSpan ClipboardTimeout = TimeSpan.FromSeconds(2);

    private readonly TextBox _box;
    private bool _nativeNext;

    public ComposerRichPaste(TextBox box)
    {
        _box = box;
        box.AddHandler(TextBox.PastingFromClipboardEvent, OnPastingFromClipboard);
    }

    /// <summary>Whether a key press is the "paste as plain text" shortcut: Ctrl+Shift+V, or Cmd+Shift+V on macOS.</summary>
    public static bool IsPlainPasteGesture(Key key, KeyModifiers modifiers)
    {
        var paste = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        return key == Key.V && modifiers.HasFlag(paste) && modifiers.HasFlag(KeyModifiers.Shift);
    }

    /// <summary>Pastes the clipboard's plain text, ignoring any HTML on it.</summary>
    public void PastePlain() => PasteNative();

    private void PasteNative()
    {
        _nativeNext = true;
        try
        {
            _box.Paste();
        }
        finally
        {
            _nativeNext = false;
        }
    }

    private void OnPastingFromClipboard(object? sender, RoutedEventArgs e)
    {
        if (_nativeNext)
        {
            // Our own plain paste (or the fall-back below) coming back through the text box.
            _nativeNext = false;
            return;
        }
        if (e is not PastingFromClipboardEventArgs { Clipboard: { } clipboard }) return;
        e.Handled = true;
        _ = PasteAsync(clipboard);
    }

    private async Task PasteAsync(IClipboard clipboard)
    {
        string? markdown = null;
        try
        {
            // The timeout covers the clipboard read and the conversion alike; the token also stops a conversion that is still running.
            using var timeout = new CancellationTokenSource(ClipboardTimeout);
            markdown = await TryReadMarkdownAsync(clipboard, timeout.Token).WaitAsync(ClipboardTimeout);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A clipboard that cannot be read as HTML in time is pasted as plain text below.
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (markdown is null)
            {
                PasteNative();
                return;
            }
            // Typed-text path of the text box: replaces the selection, honours undo, and keeps the caret after the insert.
            _box.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = markdown });
        });
    }

    /// <summary>
    /// The Markdown for the HTML on <paramref name="clipboard"/>, or null when the paste should stay plain: no HTML, an image on
    /// the clipboard (image paste keeps its own handling), HTML without a link worth preserving, or HTML too large or deeply
    /// nested to convert. Only the clipboard reads run on the calling (UI) thread; decoding and conversion run on the pool.
    /// </summary>
    internal static async Task<string?> TryReadMarkdownAsync(IClipboard clipboard, CancellationToken cancellationToken = default)
    {
        using var data = await clipboard.TryGetDataAsync();
        if (data is null || data.Formats.Contains(DataFormat.Bitmap)) return null;
        var format = data.Formats.FirstOrDefault(IsHtmlFormat);
        if (format is null) return null;

        foreach (var item in data.Items)
        {
            if (!item.Formats.Contains(format)) continue;
            var raw = await item.TryGetRawAsync(format);
            var markdown = await Task.Run(() => ConvertClipboardValueCancellable(raw, null, cancellationToken), cancellationToken);
            if (markdown is not null) return markdown;
        }
        return null;
    }

    /// <summary>
    /// Markdown for one raw clipboard HTML value (CPU-bound: call it off the UI thread). A CF_HTML payload is cut to the copied
    /// fragment on its original bytes first; anything whose selection cannot be determined safely, and any payload too big to be
    /// worth decoding, yields null so the plain text is pasted.
    /// </summary>
    internal static string? ConvertClipboardValue(object? raw, Func<byte[], string?>? ansi = null) =>
        ConvertClipboardValueCancellable(raw, ansi, CancellationToken.None);

    /// <inheritdoc cref="ConvertClipboardValue"/>
    internal static string? ConvertClipboardValueCancellable(object? raw, Func<byte[], string?>? ansi, CancellationToken cancellationToken)
    {
        string? html;
        switch (raw)
        {
            case byte[] bytes when bytes.Length > HtmlClipboardMarkdown.MaxHtmlChars * 4:
                return null;
            case byte[] bytes when HtmlClipboardMarkdown.IsCfHtml(bytes):
                html = HtmlClipboardMarkdown.ExtractCfHtmlFragment(bytes, ansi);
                break;
            default:
                html = DecodeClipboardValue(raw, ansi);
                break;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return string.IsNullOrEmpty(html) ? null : HtmlClipboardMarkdown.ConvertCancellable(html, cancellationToken);
    }

    /// <summary>
    /// HTML goes by a different name on every platform (<c>text/html</c> on Linux and the web, <c>public.html</c> on macOS,
    /// <c>HTML Format</c> on Windows), so a format counts when its identifier says "html".
    /// </summary>
    internal static bool IsHtmlFormat(DataFormat format) =>
        format.Kind == DataFormatKind.Platform && format.Identifier.Contains("html", StringComparison.OrdinalIgnoreCase);

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>
    /// A clipboard value as text: strings as they are; bytes as UTF-16 when they start with a byte-order mark, else UTF-8. Bytes that
    /// are not valid UTF-8 (some older Windows programs put CF_HTML on the clipboard in the ANSI code page) are read with
    /// <paramref name="ansi"/> (default: the Windows ANSI code page) instead of turning every accented or CJK letter into U+FFFD.
    /// </summary>
    internal static string? DecodeClipboardValue(object? raw, Func<byte[], string?>? ansi = null)
    {
        switch (raw)
        {
            case string text:
                return text;
            case byte[] { Length: > 1 } bytes when bytes[0] == 0xFF && bytes[1] == 0xFE:
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            case byte[] { Length: > 1 } bytes when bytes[0] == 0xFE && bytes[1] == 0xFF:
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            case byte[] bytes:
                var end = bytes.Length;
                while (end > 0 && bytes[end - 1] == 0) end--;
                try
                {
                    return StrictUtf8.GetString(bytes, 0, end);
                }
                catch (DecoderFallbackException)
                {
                    var trimmed = bytes[..end];
                    return (ansi is null ? WindowsAnsi.TryDecode(trimmed) : ansi(trimmed)) ?? Encoding.UTF8.GetString(trimmed);
                }
            default:
                return null;
        }
    }
}
