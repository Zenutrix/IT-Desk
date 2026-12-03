using System.Text;

namespace ITDesk.Terminal;

public enum TerminalKey
{
    None,
    Enter, Backspace, Tab, Escape,
    Up, Down, Left, Right,
    Home, End, Insert, Delete, PageUp, PageDown,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
}

[Flags]
public enum TerminalModifiers { None = 0, Shift = 1, Alt = 2, Control = 4 }

public enum MouseButton { Left = 0, Middle = 1, Right = 2, None = 3, WheelUp = 64, WheelDown = 65 }

/// <summary>Übersetzt Tasten, Text und Maus in Byte-Folgen für den Host (xterm-Konventionen).</summary>
public static class TerminalInput
{
    public static string? EncodeKey(TerminalKey key, TerminalModifiers mods, bool applicationCursorKeys)
    {
        var m = ModifierParam(mods);
        switch (key)
        {
            case TerminalKey.Enter: return (mods & TerminalModifiers.Alt) != 0 ? "\e\r" : "\r";
            case TerminalKey.Backspace:
                if ((mods & TerminalModifiers.Control) != 0) return "\b";
                return (mods & TerminalModifiers.Alt) != 0 ? "\e\x7f" : "\x7f";
            case TerminalKey.Tab: return (mods & TerminalModifiers.Shift) != 0 ? "\e[Z" : "\t";
            case TerminalKey.Escape: return "\e";
            case TerminalKey.Up: return Cursor('A', m, applicationCursorKeys);
            case TerminalKey.Down: return Cursor('B', m, applicationCursorKeys);
            case TerminalKey.Right: return Cursor('C', m, applicationCursorKeys);
            case TerminalKey.Left: return Cursor('D', m, applicationCursorKeys);
            case TerminalKey.Home: return Cursor('H', m, applicationCursorKeys);
            case TerminalKey.End: return Cursor('F', m, applicationCursorKeys);
            case TerminalKey.Insert: return Tilde(2, m);
            case TerminalKey.Delete: return Tilde(3, m);
            case TerminalKey.PageUp: return Tilde(5, m);
            case TerminalKey.PageDown: return Tilde(6, m);
            case TerminalKey.F1: return Ss3('P', m);
            case TerminalKey.F2: return Ss3('Q', m);
            case TerminalKey.F3: return Ss3('R', m);
            case TerminalKey.F4: return Ss3('S', m);
            case TerminalKey.F5: return Tilde(15, m);
            case TerminalKey.F6: return Tilde(17, m);
            case TerminalKey.F7: return Tilde(18, m);
            case TerminalKey.F8: return Tilde(19, m);
            case TerminalKey.F9: return Tilde(20, m);
            case TerminalKey.F10: return Tilde(21, m);
            case TerminalKey.F11: return Tilde(23, m);
            case TerminalKey.F12: return Tilde(24, m);
            default: return null;
        }
    }

    /// <summary>Strg + Zeichen als Steuerzeichen (Strg+C → 0x03); null, wenn es keines gibt.</summary>
    public static string? EncodeControl(char c, bool alt)
    {
        int? code = c switch
        {
            >= 'a' and <= 'z' => c - 'a' + 1,
            >= 'A' and <= 'Z' => c - 'A' + 1,
            ' ' or '@' or '2' => 0,
            '[' or '3' => 0x1B,
            '\\' or '4' => 0x1C,
            ']' or '5' => 0x1D,
            '^' or '6' => 0x1E,
            '_' or '-' or '7' => 0x1F,
            '8' or '?' => 0x7F,
            _ => null,
        };
        if (code is null) return null;
        var s = ((char)code.Value).ToString();
        return alt ? "\e" + s : s;
    }

    /// <summary>Einfügen: Zeilenumbrüche als CR, optional mit Bracketed Paste.</summary>
    public static string EncodePaste(string text, bool bracketed)
    {
        var normalized = text.Replace("\r\n", "\r").Replace('\n', '\r');
        if (!bracketed) return normalized;
        // Endmarke im Text würde den Bracketed-Paste-Modus vorzeitig beenden → entfernen.
        normalized = normalized.Replace("\e[201~", "");
        return "\e[200~" + normalized + "\e[201~";
    }

    /// <summary>Mausereignis; x/y sind 0-basiert. Liefert null, wenn die Kodierung die Position nicht darstellen kann.</summary>
    public static string? EncodeMouse(MouseButton button, bool release, bool motion, int x, int y, TerminalModifiers mods, bool sgr)
    {
        var code = (int)button;
        if ((mods & TerminalModifiers.Shift) != 0) code |= 4;
        if ((mods & TerminalModifiers.Alt) != 0) code |= 8;
        if ((mods & TerminalModifiers.Control) != 0) code |= 16;
        if (motion) code |= 32;

        if (sgr) return $"\e[<{code};{x + 1};{y + 1}{(release ? 'm' : 'M')}";

        if (release) code = (code & ~3) | 3;
        if (x + 1 + 32 > 255 || y + 1 + 32 > 255) return null;
        var sb = new StringBuilder("\e[M");
        sb.Append((char)(32 + code)).Append((char)(32 + x + 1)).Append((char)(32 + y + 1));
        return sb.ToString();
    }

    private static int ModifierParam(TerminalModifiers mods)
    {
        var m = 0;
        if ((mods & TerminalModifiers.Shift) != 0) m |= 1;
        if ((mods & TerminalModifiers.Alt) != 0) m |= 2;
        if ((mods & TerminalModifiers.Control) != 0) m |= 4;
        return m == 0 ? 0 : m + 1;
    }

    private static string Cursor(char c, int m, bool app) =>
        m != 0 ? $"\e[1;{m}{c}" : app ? $"\eO{c}" : $"\e[{c}";

    private static string Tilde(int n, int m) => m != 0 ? $"\e[{n};{m}~" : $"\e[{n}~";

    private static string Ss3(char c, int m) => m != 0 ? $"\e[1;{m}{c}" : $"\eO{c}";
}

/// <summary>Farbschema eines Terminals (RGB als 0xRRGGBB).</summary>
public sealed class TerminalPalette
{
    private readonly uint[] _colors = new uint[256];

    public TerminalPalette(uint foreground, uint background, uint cursor, uint selection, ReadOnlySpan<uint> ansi16)
    {
        Foreground = foreground;
        Background = background;
        Cursor = cursor;
        Selection = selection;
        ansi16[..16].CopyTo(_colors);
        int[] steps = [0, 95, 135, 175, 215, 255];
        for (var i = 0; i < 216; i++)
            _colors[16 + i] = (uint)(steps[i / 36] << 16 | steps[i / 6 % 6] << 8 | steps[i % 6]);
        for (var i = 0; i < 24; i++)
        {
            var v = (uint)(8 + i * 10);
            _colors[232 + i] = v << 16 | v << 8 | v;
        }
    }

    public uint Foreground { get; }
    public uint Background { get; }
    public uint Cursor { get; }
    public uint Selection { get; }

    public uint this[int index] => _colors[index & 0xFF];

    public uint Resolve(TermColor color, bool foreground, bool bold)
    {
        if (color.IsRgb) return color.RgbValue;
        if (color.IsIndexed)
        {
            var i = color.Index;
            if (bold && foreground && i < 8) i += 8;
            return _colors[i];
        }
        return foreground ? Foreground : Background;
    }

    /// <summary>Dunkles Standardschema in IT-Desk-Farben.</summary>
    public static TerminalPalette Default { get; } = new(
        foreground: 0xD8E3F0,
        background: 0x0C1828,
        cursor: 0x65B4FF,
        selection: 0x247BCC,
        ansi16:
        [
            0x1B2A3D, 0xE5534B, 0x57C38A, 0xE6B450, 0x4A9EEA, 0xB083F0, 0x39C5CF, 0xC5D0DC,
            0x4E6580, 0xFF7B72, 0x7EE2A8, 0xF5CD6B, 0x79BBFF, 0xCDA7FF, 0x6FE0E8, 0xFFFFFF,
        ]);
}
