using Avalonia.Input;

namespace Octopus.App.Shell.Keymap;

/// <summary>Canonical parsing, validation, and serialization for customizable keyboard gestures.</summary>
public static class ShortcutGesture
{
    private const KeyModifiers SupportedModifiers =
        KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift | KeyModifiers.Meta;

    public static KeyModifiers NormalizeModifiers(KeyModifiers modifiers) => modifiers & SupportedModifiers;

    public static bool Equals(KeyGesture a, KeyGesture b) =>
        a.Key == b.Key && NormalizeModifiers(a.KeyModifiers) == NormalizeModifiers(b.KeyModifiers);

    public static bool IsModifierKey(Key key) => key is
        Key.None or
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftShift or Key.RightShift or
        Key.LeftAlt or Key.RightAlt or
        Key.LWin or Key.RWin or
        Key.DeadCharProcessed or
        Key.CapsLock or Key.NumLock or Key.Scroll;

    public static bool IsFunctionKey(Key key) => key is >= Key.F1 and <= Key.F24;

    /// <summary>
    /// Checks whether a key press can be bound as a global application shortcut.
    /// Modifier-only keys are ignored while waiting; bare Escape cancels capture; non-function keys require Ctrl, Alt, or Meta.
    /// </summary>
    public static bool IsBindableKeyPress(Key key, KeyModifiers modifiers, out bool isCancelKey, out bool needsModifier)
    {
        var norm = NormalizeModifiers(modifiers);
        isCancelKey = key == Key.Escape && norm == KeyModifiers.None;
        if (isCancelKey || IsModifierKey(key))
        {
            needsModifier = false;
            return false;
        }
        if (!IsFunctionKey(key) && (norm & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == KeyModifiers.None)
        {
            needsModifier = true;
            return false;
        }
        needsModifier = false;
        return true;
    }

    /// <summary>Formats a gesture in canonical cross-platform form (e.g. <c>Meta+P</c>, <c>Ctrl+Shift+T</c>).</summary>
    public static string FormatCanonical(KeyGesture gesture)
    {
        var norm = NormalizeModifiers(gesture.KeyModifiers);
        var parts = new List<string>(5);
        if (norm.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (norm.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (norm.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (norm.HasFlag(KeyModifiers.Meta)) parts.Add("Meta");
        parts.Add(gesture.Key.ToString());
        return string.Join("+", parts);
    }

    public static string FormatCanonicalList(IReadOnlyList<KeyGesture> gestures) =>
        string.Join("; ", gestures.Select(FormatCanonical));

    public static bool TryParseList(string? text, out IReadOnlyList<KeyGesture> gestures)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            gestures = [];
            return false;
        }
        var parsed = new List<KeyGesture>();
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryParse(part, out var gesture) || gesture is null)
            {
                gestures = [];
                return false;
            }
            if (!parsed.Any(existing => Equals(existing, gesture)))
            {
                parsed.Add(gesture);
            }
        }
        gestures = parsed;
        return parsed.Count > 0;
    }

    public static bool TryParse(string? text, out KeyGesture? gesture)
    {
        gesture = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var raw = text.Trim();
        var modifiers = KeyModifiers.None;

        // Support compact macOS symbol notation like "⌘P", "⌘⇧P", "⌘⌥T".
        if (!raw.Contains('+', StringComparison.Ordinal))
        {
            var index = 0;
            while (index < raw.Length && TryParseModifierSymbol(raw[index], out var mod))
            {
                modifiers |= mod;
                index++;
            }
            if (index > 0)
            {
                var keyPart = raw[index..].Trim();
                if (TryParseKey(keyPart, out var symKey))
                {
                    gesture = new KeyGesture(symKey, modifiers);
                    return true;
                }
                return false;
            }
        }

        // Split '+' separated tokens while keeping a trailing '+' (key '+') intact.
        var tokens = SplitGestureTokens(raw);
        if (tokens.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < tokens.Count - 1; i++)
        {
            if (!TryParseModifier(tokens[i], out var mod))
            {
                return false;
            }
            modifiers |= mod;
        }

        if (!TryParseKey(tokens[^1], out var key))
        {
            return false;
        }

        gesture = new KeyGesture(key, modifiers);
        return true;
    }

    private static List<string> SplitGestureTokens(string raw)
    {
        var tokens = new List<string>();
        var start = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '+')
            {
                continue;
            }
            var segment = raw[start..i].Trim();
            if (segment.Length > 0)
            {
                tokens.Add(segment);
            }
            start = i + 1;
        }
        if (start < raw.Length)
        {
            var tail = raw[start..].Trim();
            if (tail.Length > 0)
            {
                tokens.Add(tail);
            }
        }
        else if (raw.EndsWith('+'))
        {
            tokens.Add("+");
        }
        return tokens;
    }

    private static bool TryParseModifierSymbol(char ch, out KeyModifiers modifier)
    {
        modifier = ch switch
        {
            '⌃' => KeyModifiers.Control,
            '⌥' => KeyModifiers.Alt,
            '⇧' => KeyModifiers.Shift,
            '⌘' => KeyModifiers.Meta,
            _ => KeyModifiers.None,
        };
        return modifier != KeyModifiers.None;
    }

    private static bool TryParseModifier(string token, out KeyModifiers modifier)
    {
        modifier = token.Trim().ToLowerInvariant() switch
        {
            "ctrl" or "control" or "⌃" => KeyModifiers.Control,
            "alt" or "opt" or "option" or "⌥" => KeyModifiers.Alt,
            "shift" or "⇧" => KeyModifiers.Shift,
            "meta" or "cmd" or "command" or "super" or "win" or "windows" or "⌘" => KeyModifiers.Meta,
            _ => KeyModifiers.None,
        };
        return modifier != KeyModifiers.None;
    }

    private static bool TryParseKey(string token, out Key key)
    {
        key = Key.None;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }
        var trimmed = token.Trim();
        key = trimmed switch
        {
            "," => Key.OemComma,
            "." => Key.OemPeriod,
            "-" => Key.OemMinus,
            "=" or "+" => Key.OemPlus,
            "/" => Key.OemQuestion,
            ";" => Key.OemSemicolon,
            "'" => Key.OemQuotes,
            "`" => Key.OemTilde,
            "\\" => Key.OemBackslash,
            "|" => Key.OemPipe,
            "[" => Key.OemOpenBrackets,
            "]" => Key.OemCloseBrackets,
            _ when trimmed.Length == 1 && trimmed[0] is >= '0' and <= '9' => Key.D0 + (trimmed[0] - '0'),
            _ => Key.None,
        };
        if (key != Key.None)
        {
            return true;
        }

        key = trimmed.ToLowerInvariant() switch
        {
            "esc" => Key.Escape,
            "enter" or "return" => Key.Return,
            "backspace" => Key.Back,
            "del" => Key.Delete,
            "pgup" => Key.PageUp,
            "pgdn" => Key.PageDown,
            "space" => Key.Space,
            _ => Key.None,
        };
        if (key != Key.None)
        {
            return true;
        }

        if (Enum.TryParse<Key>(trimmed, ignoreCase: true, out var parsed) && !IsModifierKey(parsed))
        {
            key = parsed;
            return true;
        }
        return false;
    }
}
