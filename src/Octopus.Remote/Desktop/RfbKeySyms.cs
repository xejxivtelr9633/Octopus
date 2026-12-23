using System.Text;

namespace Octopus.Remote.Desktop;

/// <summary>Standard X11 KeySyms used by RFB <c>KeyEvent</c> messages (RFC 6143 §7.5.4).</summary>
public static class RfbKeySyms
{
    public const uint BackSpace = 0xFF08;
    public const uint Tab = 0xFF09;
    public const uint Return = 0xFF0D;
    public const uint Escape = 0xFF1B;
    public const uint Insert = 0xFF63;
    public const uint Delete = 0xFFFF;
    public const uint Home = 0xFF50;
    public const uint Left = 0xFF51;
    public const uint Up = 0xFF52;
    public const uint Right = 0xFF53;
    public const uint Down = 0xFF54;
    public const uint PageUp = 0xFF55;
    public const uint PageDown = 0xFF56;
    public const uint End = 0xFF57;
    public const uint F1 = 0xFFBE;
    public const uint F2 = 0xFFBF;
    public const uint F3 = 0xFFC0;
    public const uint F4 = 0xFFC1;
    public const uint F5 = 0xFFC2;
    public const uint F6 = 0xFFC3;
    public const uint F7 = 0xFFC4;
    public const uint F8 = 0xFFC5;
    public const uint F9 = 0xFFC6;
    public const uint F10 = 0xFFC7;
    public const uint F11 = 0xFFC8;
    public const uint F12 = 0xFFC9;
    public const uint ShiftL = 0xFFE1;
    public const uint ShiftR = 0xFFE2;
    public const uint ControlL = 0xFFE3;
    public const uint ControlR = 0xFFE4;
    public const uint CapsLock = 0xFFE5;
    public const uint MetaL = 0xFFE7;
    public const uint AltL = 0xFFE9;
    public const uint AltR = 0xFFEA;
    public const uint SuperL = 0xFFEB;
    public const uint SuperR = 0xFFEC;

    /// <summary>Converts a Unicode scalar value to its X11 KeySym (Latin-1 maps 1:1; others use <c>0x01000000 | cp</c>).</summary>
    public static uint FromRune(Rune rune)
    {
        var cp = rune.Value;
        if (cp == '\n' || cp == '\r') return Return;
        if (cp == '\t') return Tab;
        if (cp is >= 0x20 and <= 0x7E or >= 0xA0 and <= 0xFF)
        {
            return (uint)cp;
        }

        return cp >= 0x100 ? (uint)(0x0100_0000 | cp) : 0;
    }

    /// <summary>Maps common logical key names (DOM / AwAUI key names) to X11 KeySyms.</summary>
    public static uint FromKeyName(string? keyName)
    {
        if (string.IsNullOrEmpty(keyName)) return 0;

        if (keyName.Length == 1)
        {
            var ch = keyName[0];
            if (ch is >= ' ' and <= '~') return ch;
        }

        return keyName switch
        {
            "Backspace" or "Back" => BackSpace,
            "Tab" => Tab,
            "Enter" or "Return" => Return,
            "Escape" or "Esc" => Escape,
            "Space" or "Spacebar" => ' ',
            "Delete" or "Del" => Delete,
            "Insert" => Insert,
            "Home" => Home,
            "End" => End,
            "PageUp" => PageUp,
            "PageDown" => PageDown,
            "ArrowLeft" or "Left" => Left,
            "ArrowUp" or "Up" => Up,
            "ArrowRight" or "Right" => Right,
            "ArrowDown" or "Down" => Down,
            "F1" => F1,
            "F2" => F2,
            "F3" => F3,
            "F4" => F4,
            "F5" => F5,
            "F6" => F6,
            "F7" => F7,
            "F8" => F8,
            "F9" => F9,
            "F10" => F10,
            "F11" => F11,
            "F12" => F12,
            "Shift" or "LeftShift" or "ShiftLeft" => ShiftL,
            "RightShift" or "ShiftRight" => ShiftR,
            "Control" or "LeftCtrl" or "ControlLeft" => ControlL,
            "RightCtrl" or "ControlRight" => ControlR,
            "Alt" or "LeftAlt" or "AltLeft" => AltL,
            "RightAlt" or "AltRight" => AltR,
            "Meta" or "Super" or "LWin" or "MetaLeft" or "OSLeft" => SuperL,
            "RWin" or "MetaRight" or "OSRight" => SuperR,
            "CapsLock" => CapsLock,
            _ when keyName.StartsWith("Key", StringComparison.Ordinal) && keyName.Length == 4 => char.ToLowerInvariant(keyName[3]),
            _ when keyName.StartsWith("Digit", StringComparison.Ordinal) && keyName.Length == 6 => keyName[5],
            _ => 0,
        };
    }
}
