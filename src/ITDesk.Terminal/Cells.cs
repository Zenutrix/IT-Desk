using System.Globalization;

namespace ITDesk.Terminal;

[Flags]
public enum CellFlags : ushort
{
    None = 0,
    Bold = 1,
    Faint = 2,
    Italic = 4,
    Underline = 8,
    Blink = 16,
    Inverse = 32,
    Hidden = 64,
    Strike = 128,
    /// <summary>Erste Hälfte eines doppelt breiten Zeichens.</summary>
    Wide = 256,
    /// <summary>Zweite Hälfte eines doppelt breiten Zeichens (ohne eigenes Zeichen).</summary>
    WideTail = 512,
}

/// <summary>Farbe einer Zelle: Standard, Palettenindex (0–255) oder RGB.</summary>
public readonly record struct TermColor(uint Raw)
{
    public static readonly TermColor Default = new(0);
    public static TermColor Indexed(int index) => new(0x0100_0000u | (uint)(index & 0xFF));
    public static TermColor Rgb(int r, int g, int b) => new(0x0200_0000u | (uint)((r & 0xFF) << 16 | (g & 0xFF) << 8 | (b & 0xFF)));

    public bool IsDefault => Raw == 0;
    public bool IsIndexed => Raw >> 24 == 1;
    public bool IsRgb => Raw >> 24 == 2;
    public int Index => (int)(Raw & 0xFF);
    public uint RgbValue => Raw & 0xFF_FFFF;
}

public struct Cell
{
    /// <summary>Unicode-Codepoint, 0 = leer.</summary>
    public int Rune;
    public TermColor Foreground;
    public TermColor Background;
    public CellFlags Flags;

    public readonly bool IsBlank => Rune is 0 or ' ' && Background.IsDefault && (Flags & ~(CellFlags.Bold | CellFlags.Italic | CellFlags.Faint | CellFlags.Blink)) == 0;
}

public sealed class TerminalLine(Cell[] cells)
{
    public Cell[] Cells { get; internal set; } = cells;

    /// <summary>Die Zeile wurde automatisch umgebrochen und setzt sich in der nächsten fort.</summary>
    public bool Wrapped { get; internal set; }

    public int Length => Cells.Length;

    public Cell this[int index] => (uint)index < (uint)Cells.Length ? Cells[index] : default;

    internal static TerminalLine Blank(int columns, TermColor background)
    {
        var cells = new Cell[columns];
        if (!background.IsDefault) cells.AsSpan().Fill(new Cell { Background = background });
        return new TerminalLine(cells);
    }

    /// <summary>Länge ohne leere Zellen am Ende.</summary>
    public int ContentLength
    {
        get
        {
            var n = Cells.Length;
            while (n > 0 && Cells[n - 1].IsBlank) n--;
            return n;
        }
    }

    internal TerminalLine Trimmed()
    {
        var n = ContentLength;
        if (n == Cells.Length) return this;
        return new TerminalLine(Cells.AsSpan(0, n).ToArray()) { Wrapped = Wrapped };
    }

    internal void Resize(int columns, TermColor background)
    {
        if (Cells.Length == columns) return;
        var old = Cells;
        var cells = new Cell[columns];
        var n = Math.Min(old.Length, columns);
        old.AsSpan(0, n).CopyTo(cells);
        if (n > 0 && (cells[n - 1].Flags & CellFlags.Wide) != 0 && n < old.Length) cells[n - 1] = new Cell { Background = background };
        if (!background.IsDefault && columns > n) cells.AsSpan(n).Fill(new Cell { Background = background });
        Cells = cells;
    }

    public override string ToString()
    {
        var sb = new System.Text.StringBuilder(Cells.Length);
        var n = ContentLength;
        for (var i = 0; i < n; i++)
        {
            var c = Cells[i];
            if ((c.Flags & CellFlags.WideTail) != 0) continue;
            sb.Append(c.Rune == 0 ? " " : char.ConvertFromUtf32(c.Rune));
        }
        return sb.ToString();
    }
}

public static class CharWidth
{
    /// <summary>Anzahl Zellen, die ein Zeichen belegt (0 für kombinierende Zeichen).</summary>
    public static int Of(int cp)
    {
        if (cp < 0x300) return cp < 0x20 || cp is >= 0x7F and < 0xA0 ? 0 : 1;
        if (cp is >= 0xD800 and <= 0xDFFF) return 1;
        switch (CharUnicodeInfo.GetUnicodeCategory(cp))
        {
            case UnicodeCategory.NonSpacingMark:
            case UnicodeCategory.EnclosingMark:
            case UnicodeCategory.Format:
                return 0;
        }
        return IsWide(cp) ? 2 : 1;
    }

    private static bool IsWide(int cp) =>
        cp is >= 0x1100 and <= 0x115F
        or >= 0x231A and <= 0x231B
        or >= 0x2329 and <= 0x232A
        or >= 0x23E9 and <= 0x23EC
        or >= 0x2E80 and <= 0x303E
        or >= 0x3041 and <= 0x33FF
        or >= 0x3400 and <= 0x4DBF
        or >= 0x4E00 and <= 0x9FFF
        or >= 0xA000 and <= 0xA4CF
        or >= 0xA960 and <= 0xA97F
        or >= 0xAC00 and <= 0xD7A3
        or >= 0xF900 and <= 0xFAFF
        or >= 0xFE10 and <= 0xFE19
        or >= 0xFE30 and <= 0xFE6F
        or >= 0xFF00 and <= 0xFF60
        or >= 0xFFE0 and <= 0xFFE6
        or >= 0x1F300 and <= 0x1F64F
        or >= 0x1F680 and <= 0x1F6FF
        or >= 0x1F900 and <= 0x1F9FF
        or >= 0x1FA70 and <= 0x1FAFF
        or >= 0x20000 and <= 0x3FFFD;
}

/// <summary>Ringpuffer für die Scrollback-Zeilen.</summary>
internal sealed class LineRing(int capacity)
{
    private TerminalLine[] _items = new TerminalLine[Math.Min(capacity, 256)];
    private int _start;

    public int Capacity { get; set; } = capacity;
    public int Count { get; private set; }

    public TerminalLine this[int index] => _items[(_start + index) % _items.Length];

    /// <summary>Fügt eine Zeile an; liefert true, wenn dabei die älteste Zeile verworfen wurde.</summary>
    public bool Add(TerminalLine line)
    {
        if (Capacity <= 0) return true;
        if (Count == _items.Length && _items.Length < Capacity)
        {
            var grown = new TerminalLine[Math.Min(Capacity, _items.Length * 2)];
            for (var i = 0; i < Count; i++) grown[i] = this[i];
            _items = grown;
            _start = 0;
        }
        if (Count < _items.Length)
        {
            _items[(_start + Count) % _items.Length] = line;
            Count++;
            return false;
        }
        _items[_start] = line;
        _start = (_start + 1) % _items.Length;
        return true;
    }

    public TerminalLine RemoveLast()
    {
        var idx = (_start + Count - 1) % _items.Length;
        var line = _items[idx];
        _items[idx] = null!;
        Count--;
        return line;
    }

    public void Clear()
    {
        Array.Clear(_items);
        _start = 0;
        Count = 0;
    }
}
