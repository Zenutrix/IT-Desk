using System.Text;

namespace ITDesk.Terminal;

public enum CursorShape { Block, Underline, Bar }

public enum MouseTracking { None, Click, Drag, Any }

/// <summary>
/// xterm-kompatibler Terminal-Emulator (Teilmenge von VT100/VT220/xterm), unabhängig von der Oberfläche.
/// Nicht threadsicher: Aufrufer synchronisieren über <see cref="SyncRoot"/>.
/// </summary>
public sealed class TerminalEmulator
{
    private enum State { Ground, Escape, EscapeIntermediate, Csi, CsiIgnore, Osc, OscEscape, StringIgnore, StringEscape }

    private const int MaxParams = 32;
    private const int MaxOscLength = 4096;
    // Echte Sequenzen haben höchstens zwei Zwischenzeichen. Ohne Grenze könnte ein
    // Server die Zeichenkette beliebig wachsen lassen (quadratischer Aufwand).
    private const int MaxIntermediates = 2;

    private TerminalLine[] _main;
    private TerminalLine[] _alt;
    private TerminalLine[] _screen;
    private readonly LineRing _scrollback;
    private bool[] _tabStops;

    // Parser
    private State _state;
    private readonly int[] _params = new int[MaxParams];
    private ulong _subParams;
    private int _paramCount;
    private char _private;
    private string _intermediates = "";
    private bool _intermediatesOverflow;
    private readonly StringBuilder _osc = new();
    private int _utf8Need;
    private int _utf8Cp;

    // Zustand
    private TermColor _fg, _bg;
    private CellFlags _flags;
    private bool _wrapPending;
    private int _top, _bottom;
    private bool _originMode;
    private bool _autoWrap = true;
    private bool _insertMode;
    private bool _newLineMode;
    private readonly bool[] _g = new bool[2]; // true = DEC-Sonderzeichen
    private int _gl;
    private int _lastPrinted = ' ';
    private SavedCursor _saved = new() { AutoWrap = true };

    private struct SavedCursor
    {
        public int X, Y;
        public TermColor Fg, Bg;
        public CellFlags Flags;
        public bool OriginMode, AutoWrap, WrapPending, G0, G1;
        public int Gl;
    }

    public TerminalEmulator(int columns = 80, int rows = 24, int scrollback = 5000)
    {
        Columns = Math.Max(2, columns);
        Rows = Math.Max(1, rows);
        _main = NewScreen(Columns, Rows);
        _alt = NewScreen(Columns, Rows);
        _screen = _main;
        _scrollback = new LineRing(scrollback);
        _tabStops = DefaultTabStops(Columns);
        _bottom = Rows - 1;
    }

    public object SyncRoot { get; } = new();

    public int Columns { get; private set; }
    public int Rows { get; private set; }
    public int CursorX { get; private set; }
    public int CursorY { get; private set; }
    public bool CursorVisible { get; private set; } = true;
    public CursorShape CursorShape { get; private set; }

    /// <summary>Cursorform aus den Einstellungen; gilt, solange das Programm keine eigene setzt (DECSCUSR 0 bzw. Reset).</summary>
    public CursorShape DefaultCursorShape
    {
        get;
        set
        {
            if (CursorShape == field) CursorShape = value;
            field = value;
            Version++;
        }
    }
    public bool ApplicationCursorKeys { get; private set; }
    public bool ApplicationKeypad { get; private set; }
    public bool BracketedPaste { get; private set; }
    public bool FocusReporting { get; private set; }
    public MouseTracking MouseTracking { get; private set; }
    public bool SgrMouse { get; private set; }
    public bool IsAlternateScreen => _screen == _alt;
    public string Title { get; private set; } = "";

    /// <summary>Wird bei jeder Änderung erhöht (für Neuzeichnen).</summary>
    public long Version { get; private set; }

    public int ScrollbackCount => _scrollback.Count;
    public int ScrollbackLimit { get => _scrollback.Capacity; set => _scrollback.Capacity = Math.Max(0, value); }

    /// <summary>Stabile Kennung der ersten Zeile (Scrollback oder Bildschirm); bleibt beim Verwerfen alter Zeilen gültig.</summary>
    public long FirstLineId { get; private set; }

    /// <summary>Gesamtzahl Zeilen (Scrollback + Bildschirm).</summary>
    public int TotalLines => _scrollback.Count + Rows;

    /// <summary>Antworten an den Host (z. B. Cursorposition).</summary>
    public event Action<byte[]>? Response;
    public event Action? Bell;
    public event Action<string>? TitleChanged;

    /// <summary>Zeile nach Index: 0 … ScrollbackCount-1 = Scrollback, danach Bildschirm.</summary>
    public TerminalLine GetLine(int index) =>
        index < _scrollback.Count ? _scrollback[index] : _screen[index - _scrollback.Count];

    /// <summary>Zeile des sichtbaren Bildschirms.</summary>
    public TerminalLine GetScreenLine(int row) => _screen[row];

    public void Feed(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            if (_utf8Need > 0)
            {
                if ((b & 0xC0) == 0x80)
                {
                    _utf8Cp = (_utf8Cp << 6) | (b & 0x3F);
                    if (--_utf8Need == 0)
                    {
                        var cp = _utf8Cp;
                        if (cp is > 0x10FFFF or >= 0xD800 and <= 0xDFFF) cp = 0xFFFD;
                        Process(cp);
                    }
                    continue;
                }
                _utf8Need = 0;
                Process(0xFFFD);
            }

            if (b < 0x80) Process(b);
            else if ((b & 0xE0) == 0xC0) { _utf8Cp = b & 0x1F; _utf8Need = 1; if (b < 0xC2) { _utf8Need = 0; Process(0xFFFD); } }
            else if ((b & 0xF0) == 0xE0) { _utf8Cp = b & 0x0F; _utf8Need = 2; }
            else if ((b & 0xF8) == 0xF0 && b <= 0xF4) { _utf8Cp = b & 0x07; _utf8Need = 3; }
            else Process(0xFFFD);
        }
        Version++;
    }

    public void Feed(string text) => Feed(Encoding.UTF8.GetBytes(text));

    // ───────────────────────────── Parser ─────────────────────────────

    private void Process(int cp)
    {
        if (cp is 0x18 or 0x1A && _state is not State.Ground) { _state = State.Ground; return; }

        switch (_state)
        {
            case State.Ground:
                if (cp < 0x20) Execute(cp);
                else if (cp != 0x7F) Print(cp);
                break;

            case State.Escape:
                if (cp == 0x1B) { BeginEscape(); }
                else if (cp < 0x20) Execute(cp);
                else if (cp == '[') { ClearParams(); _state = State.Csi; }
                else if (cp == ']') { _osc.Clear(); _state = State.Osc; }
                else if (cp is 'P' or 'X' or '^' or '_') _state = State.StringIgnore;
                else if (cp is >= 0x20 and <= 0x2F) { AddIntermediate(cp); _state = State.EscapeIntermediate; }
                else { _state = State.Ground; EscDispatch(cp); }
                break;

            case State.EscapeIntermediate:
                if (cp == 0x1B) BeginEscape();
                else if (cp < 0x20) Execute(cp);
                else if (cp is >= 0x20 and <= 0x2F) AddIntermediate(cp);
                else { _state = State.Ground; if (!_intermediatesOverflow) EscDispatch(cp); }
                break;

            case State.Csi:
            case State.CsiIgnore:
                if (cp == 0x1B) BeginEscape();
                else if (cp < 0x20) Execute(cp);
                else if (cp is >= '0' and <= '9')
                {
                    if (_paramCount == 0) _paramCount = 1;
                    ref var p = ref _params[_paramCount - 1];
                    p = p < 0 ? cp - '0' : Math.Min(p * 10 + (cp - '0'), 65535);
                }
                else if (cp is ';' or ':')
                {
                    if (_paramCount == 0) _paramCount = 1;
                    if (_paramCount < MaxParams)
                    {
                        if (cp == ':') _subParams |= 1UL << _paramCount;
                        _params[_paramCount++] = -1;
                    }
                    else _state = State.CsiIgnore;
                }
                else if (cp is >= '<' and <= '?')
                {
                    if (_paramCount == 0 && _private == '\0' && _intermediates.Length == 0) _private = (char)cp;
                    else _state = State.CsiIgnore;
                }
                else if (cp is >= 0x20 and <= 0x2F) { if (!AddIntermediate(cp)) _state = State.CsiIgnore; }
                else if (cp is >= 0x40 and <= 0x7E)
                {
                    var ignore = _state == State.CsiIgnore;
                    _state = State.Ground;
                    if (!ignore) CsiDispatch((char)cp);
                }
                break;

            case State.Osc:
                if (cp == 0x07) { _state = State.Ground; OscDispatch(); }
                else if (cp == 0x1B) _state = State.OscEscape;
                else if (cp >= 0x20 && _osc.Length < MaxOscLength) _osc.Append(char.ConvertFromUtf32(cp));
                break;

            case State.OscEscape:
                OscDispatch();
                if (cp == '\\') _state = State.Ground;
                else { BeginEscape(); Process(cp); }
                break;

            case State.StringIgnore:
                if (cp == 0x1B) _state = State.StringEscape;
                break;

            case State.StringEscape:
                if (cp == '\\') _state = State.Ground;
                else if (cp != 0x1B) _state = State.StringIgnore;
                break;
        }
    }

    /// <summary>Hängt ein Zwischenzeichen an; false, wenn die Grenze überschritten ist.</summary>
    private bool AddIntermediate(int cp)
    {
        if (_intermediates.Length >= MaxIntermediates)
        {
            _intermediatesOverflow = true;
            return false;
        }
        _intermediates += (char)cp;
        return true;
    }

    private void BeginEscape()
    {
        _intermediates = "";
        _intermediatesOverflow = false;
        _state = State.Escape;
    }

    private void ClearParams()
    {
        _paramCount = 0;
        _subParams = 0;
        _private = '\0';
        _intermediates = "";
        _intermediatesOverflow = false;
        Array.Fill(_params, -1);
    }

    private int Param(int index, int fallback) => index < _paramCount && _params[index] >= 0 ? _params[index] : fallback;

    /// <summary>Parameter für Zählwerte: 0 und fehlend bedeuten 1.</summary>
    private int Count(int index = 0) => Math.Max(1, Param(index, 1));

    private bool IsSub(int index) => (_subParams & (1UL << index)) != 0;

    private void Execute(int c)
    {
        switch (c)
        {
            case 0x07: Bell?.Invoke(); break;
            case 0x08:
                _wrapPending = false;
                if (CursorX > 0) CursorX--;
                break;
            case 0x09: TabForward(1); break;
            case 0x0A:
            case 0x0B:
            case 0x0C:
                LineFeed();
                if (_newLineMode) CursorX = 0;
                break;
            case 0x0D:
                CursorX = 0;
                _wrapPending = false;
                break;
            case 0x0E: _gl = 1; break;
            case 0x0F: _gl = 0; break;
            case 0x1B: BeginEscape(); break;
        }
    }

    private void EscDispatch(int c)
    {
        if (_intermediates.Length > 0)
        {
            var i = _intermediates[0];
            if (i is '(' or ')') _g[i == '(' ? 0 : 1] = c == '0';
            else if (i == '#' && c == '8') ScreenAlignment();
            _intermediates = "";
            return;
        }

        switch (c)
        {
            case '7': SaveCursor(); break;
            case '8': RestoreCursor(); break;
            case 'D': LineFeed(); break;
            case 'E': LineFeed(); CursorX = 0; break;
            case 'H': _tabStops[CursorX] = true; break;
            case 'M': ReverseIndex(); break;
            case 'c': Reset(); break;
            case '=': ApplicationKeypad = true; break;
            case '>': ApplicationKeypad = false; break;
        }
    }

    private void OscDispatch()
    {
        var s = _osc.ToString();
        _osc.Clear();
        var sep = s.IndexOf(';');
        if (sep <= 0) return;
        var cmd = s.AsSpan(0, sep);
        if (cmd is "0" or "2")
        {
            var title = new string(s.AsSpan(sep + 1).ToArray().Where(ch => !char.IsControl(ch)).Take(256).ToArray());
            Title = title;
            TitleChanged?.Invoke(title);
        }
        // Bewusst ignoriert: OSC 52 (Zwischenablage), OSC 8 (Links) und alles Weitere.
    }

    private void CsiDispatch(char final)
    {
        if (_intermediates.Length > 0)
        {
            if (_intermediates == " " && final == 'q')
            {
                CursorShape = Param(0, 0) switch { 0 => DefaultCursorShape, 3 or 4 => CursorShape.Underline, 5 or 6 => CursorShape.Bar, _ => CursorShape.Block };
            }
            else if (_intermediates == "!" && final == 'p') SoftReset();
            return;
        }

        if (_private is '?' or '>' or '=' or '<')
        {
            switch (final)
            {
                case 'h' when _private == '?': for (var i = 0; i < Math.Max(_paramCount, 1); i++) SetPrivateMode(Param(i, 0), true); break;
                case 'l' when _private == '?': for (var i = 0; i < Math.Max(_paramCount, 1); i++) SetPrivateMode(Param(i, 0), false); break;
                case 'c' when _private == '>': Respond("\e[>0;10;1c"); break;
                case 'n' when _private == '?' && Param(0, 0) == 6: Respond($"\e[?{ReportY()};{CursorX + 1};1R"); break;
                case 'J' when _private == '?': EraseDisplay(Param(0, 0)); break;
                case 'K' when _private == '?': EraseLine(Param(0, 0)); break;
            }
            return;
        }

        switch (final)
        {
            case '@': InsertChars(Count()); break;
            case 'A': CursorUp(Count()); break;
            case 'B': CursorDown(Count()); break;
            case 'C': CursorForward(Count()); break;
            case 'D': CursorBack(Count()); break;
            case 'E': CursorDown(Count()); CursorX = 0; break;
            case 'F': CursorUp(Count()); CursorX = 0; break;
            case 'G': case '`': SetColumn(Count() - 1); break;
            case 'H': case 'f': SetPosition(Count(0) - 1, Count(1) - 1); break;
            case 'I': TabForward(Count()); break;
            case 'J': EraseDisplay(Param(0, 0)); break;
            case 'K': EraseLine(Param(0, 0)); break;
            case 'L': InsertLines(Count()); break;
            case 'M': DeleteLines(Count()); break;
            case 'P': DeleteChars(Count()); break;
            case 'S': ScrollUp(Count()); break;
            case 'T': if (_paramCount <= 1) ScrollDown(Count()); break;
            case 'X': EraseChars(Count()); break;
            case 'Z': TabBackward(Count()); break;
            case 'a': CursorForward(Count()); break;
            case 'b': for (var i = Math.Min(Count(), 65535); i > 0; i--) Print(_lastPrinted); break;
            case 'c': if (Param(0, 0) == 0) Respond("\e[?62;22c"); break;
            case 'd': SetPosition(Count() - 1, CursorX); break;
            case 'e': CursorDown(Count()); break;
            case 'g':
                if (Param(0, 0) == 0) _tabStops[CursorX] = false;
                else if (Param(0, 0) == 3) Array.Clear(_tabStops);
                break;
            case 'h': for (var i = 0; i < Math.Max(_paramCount, 1); i++) SetMode(Param(i, 0), true); break;
            case 'l': for (var i = 0; i < Math.Max(_paramCount, 1); i++) SetMode(Param(i, 0), false); break;
            case 'm': SelectGraphicRendition(); break;
            case 'n':
                if (Param(0, 0) == 5) Respond("\e[0n");
                else if (Param(0, 0) == 6) Respond($"\e[{ReportY()};{CursorX + 1}R");
                break;
            case 'r': SetMargins(Param(0, 1), Param(1, Rows)); break;
            case 's': SaveCursor(); break;
            case 'u': RestoreCursor(); break;
            case 't':
                if (Param(0, 0) == 18) Respond($"\e[8;{Rows};{Columns}t");
                break;
        }
    }

    private int ReportY() => (_originMode ? CursorY - _top : CursorY) + 1;

    private void Respond(string s) => Response?.Invoke(Encoding.ASCII.GetBytes(s));

    // ───────────────────────────── Modi ─────────────────────────────

    private void SetMode(int mode, bool on)
    {
        switch (mode)
        {
            case 4: _insertMode = on; break;
            case 20: _newLineMode = on; break;
        }
    }

    private void SetPrivateMode(int mode, bool on)
    {
        switch (mode)
        {
            case 1: ApplicationCursorKeys = on; break;
            case 6:
                _originMode = on;
                SetPosition(0, 0);
                break;
            case 7: _autoWrap = on; if (!on) _wrapPending = false; break;
            case 25: CursorVisible = on; break;
            case 47:
            case 1047:
                SwitchScreen(on, clearOnEnter: mode == 1047);
                break;
            case 1048:
                if (on) SaveCursor(); else RestoreCursor();
                break;
            case 1049:
                if (on && !IsAlternateScreen)
                {
                    SaveCursor();
                    SwitchScreen(true, clearOnEnter: true);
                }
                else if (!on && IsAlternateScreen)
                {
                    SwitchScreen(false, clearOnEnter: false);
                    RestoreCursor();
                }
                break;
            case 1000: MouseTracking = on ? MouseTracking.Click : MouseTracking.None; break;
            case 1002: MouseTracking = on ? MouseTracking.Drag : MouseTracking.None; break;
            case 1003: MouseTracking = on ? MouseTracking.Any : MouseTracking.None; break;
            case 1004: FocusReporting = on; break;
            case 1006: SgrMouse = on; break;
            case 2004: BracketedPaste = on; break;
        }
    }

    private void SwitchScreen(bool alternate, bool clearOnEnter)
    {
        if (alternate == IsAlternateScreen) return;
        if (alternate)
        {
            _screen = _alt;
            if (clearOnEnter) ClearScreen(_alt);
        }
        else
        {
            _screen = _main;
        }
        _wrapPending = false;
    }

    private void ClearScreen(TerminalLine[] screen)
    {
        for (var i = 0; i < screen.Length; i++) screen[i] = TerminalLine.Blank(Columns, _bg);
    }

    private void SelectGraphicRendition()
    {
        if (_paramCount == 0)
        {
            ResetAttributes();
            return;
        }

        for (var i = 0; i < _paramCount; i++)
        {
            var p = Param(i, 0);
            switch (p)
            {
                case 0: ResetAttributes(); break;
                case 1: _flags |= CellFlags.Bold; break;
                case 2: _flags |= CellFlags.Faint; break;
                case 3: _flags |= CellFlags.Italic; break;
                case 4:
                    if (i + 1 < _paramCount && IsSub(i + 1))
                    {
                        if (Param(i + 1, 1) == 0) _flags &= ~CellFlags.Underline; else _flags |= CellFlags.Underline;
                        i++;
                    }
                    else _flags |= CellFlags.Underline;
                    break;
                case 5: case 6: _flags |= CellFlags.Blink; break;
                case 7: _flags |= CellFlags.Inverse; break;
                case 8: _flags |= CellFlags.Hidden; break;
                case 9: _flags |= CellFlags.Strike; break;
                case 21: _flags |= CellFlags.Underline; break;
                case 22: _flags &= ~(CellFlags.Bold | CellFlags.Faint); break;
                case 23: _flags &= ~CellFlags.Italic; break;
                case 24: _flags &= ~CellFlags.Underline; break;
                case 25: _flags &= ~CellFlags.Blink; break;
                case 27: _flags &= ~CellFlags.Inverse; break;
                case 28: _flags &= ~CellFlags.Hidden; break;
                case 29: _flags &= ~CellFlags.Strike; break;
                case >= 30 and <= 37: _fg = TermColor.Indexed(p - 30); break;
                case 38: _fg = ExtendedColor(ref i, _fg); break;
                case 39: _fg = TermColor.Default; break;
                case >= 40 and <= 47: _bg = TermColor.Indexed(p - 40); break;
                case 48: _bg = ExtendedColor(ref i, _bg); break;
                case 49: _bg = TermColor.Default; break;
                case >= 90 and <= 97: _fg = TermColor.Indexed(p - 90 + 8); break;
                case >= 100 and <= 107: _bg = TermColor.Indexed(p - 100 + 8); break;
            }
        }
    }

    private TermColor ExtendedColor(ref int i, TermColor current)
    {
        if (i + 1 < _paramCount && IsSub(i + 1))
        {
            // Doppelpunkt-Form: 38:5:n oder 38:2:[farbraum]:r:g:b
            var j = i + 1;
            while (j < _paramCount && IsSub(j)) j++;
            var n = j - (i + 1);
            var kind = Param(i + 1, 0);
            var result = current;
            if (kind == 5 && n >= 2) result = TermColor.Indexed(Param(i + 2, 0));
            else if (kind == 2 && n >= 5) result = TermColor.Rgb(Param(i + 3, 0), Param(i + 4, 0), Param(i + 5, 0));
            else if (kind == 2 && n == 4) result = TermColor.Rgb(Param(i + 2, 0), Param(i + 3, 0), Param(i + 4, 0));
            i = j - 1;
            return result;
        }

        var mode = Param(i + 1, 0);
        if (mode == 5 && i + 2 < _paramCount)
        {
            i += 2;
            return TermColor.Indexed(Param(i, 0));
        }
        if (mode == 2 && i + 4 < _paramCount)
        {
            var c = TermColor.Rgb(Param(i + 2, 0), Param(i + 3, 0), Param(i + 4, 0));
            i += 4;
            return c;
        }
        i = _paramCount;
        return current;
    }

    private void ResetAttributes()
    {
        _fg = TermColor.Default;
        _bg = TermColor.Default;
        _flags = CellFlags.None;
    }

    // ───────────────────────────── Schreiben ─────────────────────────────

    private static readonly int[] DecSpecial =
    [
        // 0x5F … 0x7E
        0x00A0, 0x25C6, 0x2592, 0x2409, 0x240C, 0x240D, 0x240A, 0x00B0, 0x00B1, 0x2424, 0x240B, 0x2518, 0x2510, 0x250C, 0x2514, 0x253C,
        0x23BA, 0x23BB, 0x2500, 0x23BC, 0x23BD, 0x251C, 0x2524, 0x2534, 0x252C, 0x2502, 0x2264, 0x2265, 0x03C0, 0x2260, 0x00A3, 0x00B7,
    ];

    private void Print(int cp)
    {
        if (_g[_gl] && cp is >= 0x5F and <= 0x7E) cp = DecSpecial[cp - 0x5F];

        var width = CharWidth.Of(cp);
        if (width == 0) return;

        if (_wrapPending)
        {
            if (_autoWrap)
            {
                _screen[CursorY].Wrapped = true;
                CursorX = 0;
                LineFeed();
            }
            _wrapPending = false;
        }

        if (width == 2 && CursorX == Columns - 1)
        {
            if (!_autoWrap) return;
            _screen[CursorY].Cells[CursorX] = BlankCell();
            _screen[CursorY].Wrapped = true;
            CursorX = 0;
            LineFeed();
        }

        if (_insertMode) InsertChars(width);

        var cells = _screen[CursorY].Cells;
        ClearWideAt(cells, CursorX);
        if (width == 2) ClearWideAt(cells, CursorX + 1);

        cells[CursorX] = new Cell { Rune = cp, Foreground = _fg, Background = _bg, Flags = _flags | (width == 2 ? CellFlags.Wide : 0) };
        if (width == 2) cells[CursorX + 1] = new Cell { Foreground = _fg, Background = _bg, Flags = _flags | CellFlags.WideTail };
        _lastPrinted = cp;

        if (CursorX + width >= Columns)
        {
            CursorX = Columns - 1;
            _wrapPending = true;
        }
        else CursorX += width;
    }

    /// <summary>Überschreibt man eine Hälfte eines breiten Zeichens, wird die andere Hälfte gelöscht.</summary>
    private void ClearWideAt(Cell[] cells, int x)
    {
        if ((uint)x >= (uint)cells.Length) return;
        var f = cells[x].Flags;
        if ((f & CellFlags.WideTail) != 0 && x > 0) cells[x - 1] = BlankCell();
        if ((f & CellFlags.Wide) != 0 && x + 1 < cells.Length) cells[x + 1] = BlankCell();
    }

    private Cell BlankCell() => new() { Background = _bg };

    private void LineFeed()
    {
        _wrapPending = false;
        if (CursorY == _bottom) ScrollUp(1);
        else if (CursorY < Rows - 1) CursorY++;
    }

    private void ReverseIndex()
    {
        _wrapPending = false;
        if (CursorY == _top) ScrollDown(1);
        else if (CursorY > 0) CursorY--;
    }

    private void ScrollUp(int n)
    {
        n = Math.Min(n, _bottom - _top + 1);
        for (var k = 0; k < n; k++)
        {
            var line = _screen[_top];
            if (_top == 0 && !IsAlternateScreen)
            {
                if (_scrollback.Add(line.Trimmed())) FirstLineId++;
            }
            Array.Copy(_screen, _top + 1, _screen, _top, _bottom - _top);
            _screen[_bottom] = TerminalLine.Blank(Columns, _bg);
        }
    }

    private void ScrollDown(int n)
    {
        n = Math.Min(n, _bottom - _top + 1);
        for (var k = 0; k < n; k++)
        {
            Array.Copy(_screen, _top, _screen, _top + 1, _bottom - _top);
            _screen[_top] = TerminalLine.Blank(Columns, _bg);
        }
    }

    private void InsertLines(int n)
    {
        if (CursorY < _top || CursorY > _bottom) return;
        n = Math.Min(n, _bottom - CursorY + 1);
        for (var k = 0; k < n; k++)
        {
            Array.Copy(_screen, CursorY, _screen, CursorY + 1, _bottom - CursorY);
            _screen[CursorY] = TerminalLine.Blank(Columns, _bg);
        }
        CursorX = 0;
        _wrapPending = false;
    }

    private void DeleteLines(int n)
    {
        if (CursorY < _top || CursorY > _bottom) return;
        n = Math.Min(n, _bottom - CursorY + 1);
        for (var k = 0; k < n; k++)
        {
            Array.Copy(_screen, CursorY + 1, _screen, CursorY, _bottom - CursorY);
            _screen[_bottom] = TerminalLine.Blank(Columns, _bg);
        }
        CursorX = 0;
        _wrapPending = false;
    }

    private void InsertChars(int n)
    {
        var cells = _screen[CursorY].Cells;
        n = Math.Min(n, Columns - CursorX);
        ClearWideAt(cells, CursorX);
        Array.Copy(cells, CursorX, cells, CursorX + n, Columns - CursorX - n);
        cells.AsSpan(CursorX, n).Fill(BlankCell());
        if ((cells[Columns - 1].Flags & CellFlags.Wide) != 0) cells[Columns - 1] = BlankCell();
        _wrapPending = false;
    }

    private void DeleteChars(int n)
    {
        var cells = _screen[CursorY].Cells;
        n = Math.Min(n, Columns - CursorX);
        ClearWideAt(cells, CursorX);
        ClearWideAt(cells, CursorX + n - 1);
        Array.Copy(cells, CursorX + n, cells, CursorX, Columns - CursorX - n);
        cells.AsSpan(Columns - n, n).Fill(BlankCell());
        _wrapPending = false;
    }

    private void EraseChars(int n)
    {
        var cells = _screen[CursorY].Cells;
        n = Math.Min(n, Columns - CursorX);
        ClearWideAt(cells, CursorX);
        ClearWideAt(cells, CursorX + n - 1);
        cells.AsSpan(CursorX, n).Fill(BlankCell());
        _wrapPending = false;
    }

    private void EraseLine(int mode)
    {
        var line = _screen[CursorY];
        var cells = line.Cells;
        switch (mode)
        {
            case 0:
                ClearWideAt(cells, CursorX);
                cells.AsSpan(CursorX).Fill(BlankCell());
                line.Wrapped = false;
                break;
            case 1:
                ClearWideAt(cells, CursorX);
                cells.AsSpan(0, CursorX + 1).Fill(BlankCell());
                break;
            case 2:
                cells.AsSpan().Fill(BlankCell());
                line.Wrapped = false;
                break;
        }
        _wrapPending = false;
    }

    private void EraseDisplay(int mode)
    {
        switch (mode)
        {
            case 0:
                EraseLine(0);
                for (var y = CursorY + 1; y < Rows; y++) _screen[y] = TerminalLine.Blank(Columns, _bg);
                break;
            case 1:
                EraseLine(1);
                for (var y = 0; y < CursorY; y++) _screen[y] = TerminalLine.Blank(Columns, _bg);
                break;
            case 2:
                // Wie viele Terminals: Inhalt vorher in den Scrollback schieben, damit "clear" nichts vernichtet.
                if (!IsAlternateScreen)
                {
                    var last = Rows - 1;
                    while (last >= 0 && _screen[last].ContentLength == 0) last--;
                    for (var y = 0; y <= last; y++)
                        if (_scrollback.Add(_screen[y].Trimmed())) FirstLineId++;
                }
                ClearScreen(_screen);
                break;
            case 3:
                FirstLineId += _scrollback.Count;
                _scrollback.Clear();
                break;
        }
        _wrapPending = false;
    }

    private void ScreenAlignment()
    {
        for (var y = 0; y < Rows; y++)
        {
            var line = TerminalLine.Blank(Columns, TermColor.Default);
            line.Cells.AsSpan().Fill(new Cell { Rune = 'E' });
            _screen[y] = line;
        }
        _top = 0;
        _bottom = Rows - 1;
        SetPosition(0, 0);
    }

    // ───────────────────────────── Cursor ─────────────────────────────

    private void CursorUp(int n)
    {
        var min = CursorY >= _top ? _top : 0;
        CursorY = Math.Max(min, CursorY - n);
        _wrapPending = false;
    }

    private void CursorDown(int n)
    {
        var max = CursorY <= _bottom ? _bottom : Rows - 1;
        CursorY = Math.Min(max, CursorY + n);
        _wrapPending = false;
    }

    private void CursorForward(int n)
    {
        CursorX = Math.Min(Columns - 1, CursorX + n);
        _wrapPending = false;
    }

    private void CursorBack(int n)
    {
        CursorX = Math.Max(0, CursorX - n);
        _wrapPending = false;
    }

    private void SetColumn(int x)
    {
        CursorX = Math.Clamp(x, 0, Columns - 1);
        _wrapPending = false;
    }

    private void SetPosition(int row, int col)
    {
        if (_originMode) CursorY = Math.Clamp(row + _top, _top, _bottom);
        else CursorY = Math.Clamp(row, 0, Rows - 1);
        CursorX = Math.Clamp(col, 0, Columns - 1);
        _wrapPending = false;
    }

    private void SetMargins(int top, int bottom)
    {
        top = Math.Max(1, top) - 1;
        bottom = Math.Min(Rows, bottom <= 0 ? Rows : bottom) - 1;
        if (top >= bottom) return;
        _top = top;
        _bottom = bottom;
        SetPosition(0, 0);
    }

    private void TabForward(int n)
    {
        var x = CursorX;
        while (n-- > 0)
        {
            x++;
            while (x < Columns - 1 && !_tabStops[x]) x++;
            if (x >= Columns - 1) { x = Columns - 1; break; }
        }
        CursorX = x;
        _wrapPending = false;
    }

    private void TabBackward(int n)
    {
        var x = CursorX;
        while (n-- > 0 && x > 0)
        {
            x--;
            while (x > 0 && !_tabStops[x]) x--;
        }
        CursorX = x;
        _wrapPending = false;
    }

    private void SaveCursor()
    {
        _saved = new SavedCursor
        {
            X = CursorX, Y = CursorY, Fg = _fg, Bg = _bg, Flags = _flags,
            OriginMode = _originMode, AutoWrap = _autoWrap, WrapPending = _wrapPending,
            G0 = _g[0], G1 = _g[1], Gl = _gl,
        };
    }

    private void RestoreCursor()
    {
        var s = _saved;
        CursorX = Math.Clamp(s.X, 0, Columns - 1);
        CursorY = Math.Clamp(s.Y, 0, Rows - 1);
        _fg = s.Fg;
        _bg = s.Bg;
        _flags = s.Flags;
        _originMode = s.OriginMode;
        _autoWrap = s.AutoWrap;
        _wrapPending = s.WrapPending;
        _g[0] = s.G0;
        _g[1] = s.G1;
        _gl = s.Gl;
    }

    private void SoftReset()
    {
        CursorVisible = true;
        _originMode = false;
        _autoWrap = true;
        _insertMode = false;
        ApplicationCursorKeys = false;
        ApplicationKeypad = false;
        _top = 0;
        _bottom = Rows - 1;
        ResetAttributes();
        _g[0] = _g[1] = false;
        _gl = 0;
        _saved = new SavedCursor { AutoWrap = true };
        _wrapPending = false;
    }

    /// <summary>Vollständiger Reset (RIS); der Scrollback bleibt erhalten.</summary>
    public void Reset()
    {
        SoftReset();
        _screen = _main;
        ClearScreen(_main);
        ClearScreen(_alt);
        CursorX = CursorY = 0;
        _newLineMode = false;
        BracketedPaste = false;
        MouseTracking = MouseTracking.None;
        SgrMouse = false;
        FocusReporting = false;
        CursorShape = DefaultCursorShape;
        _tabStops = DefaultTabStops(Columns);
        Version++;
    }

    // ───────────────────────────── Größe ─────────────────────────────

    public void Resize(int columns, int rows)
    {
        columns = Math.Max(2, columns);
        rows = Math.Max(1, rows);
        if (columns == Columns && rows == Rows) return;
        var wasAlt = IsAlternateScreen;

        // Hauptbildschirm: überzählige Zeilen wandern in den Scrollback bzw. kommen von dort zurück.
        var mainCursorY = wasAlt ? _saved.Y : CursorY;
        _main = ResizeMain(_main, rows, ref mainCursorY, pullFromScrollback: !wasAlt);
        if (wasAlt) _saved.Y = mainCursorY; else CursorY = mainCursorY;

        // Alternativer Bildschirm: unten abschneiden bzw. auffüllen.
        var alt = new TerminalLine[rows];
        for (var y = 0; y < rows; y++) alt[y] = y < _alt.Length ? _alt[y] : TerminalLine.Blank(columns, TermColor.Default);
        _alt = alt;

        foreach (var line in _main) line.Resize(columns, TermColor.Default);
        foreach (var line in _alt) line.Resize(columns, TermColor.Default);

        _screen = wasAlt ? _alt : _main;

        var stops = DefaultTabStops(columns);
        Array.Copy(_tabStops, stops, Math.Min(_tabStops.Length, columns));
        _tabStops = stops;

        Columns = columns;
        Rows = rows;
        _top = 0;
        _bottom = rows - 1;
        CursorX = Math.Clamp(CursorX, 0, columns - 1);
        CursorY = Math.Clamp(CursorY, 0, rows - 1);
        _saved.X = Math.Clamp(_saved.X, 0, columns - 1);
        _saved.Y = Math.Clamp(_saved.Y, 0, rows - 1);
        _wrapPending = false;
        Version++;
    }

    private TerminalLine[] ResizeMain(TerminalLine[] old, int rows, ref int cursorY, bool pullFromScrollback)
    {
        var list = new List<TerminalLine>(old);
        if (rows < list.Count)
        {
            // Erst leere Zeilen unterhalb des Cursors entfernen …
            while (list.Count > rows && list.Count - 1 > cursorY && list[^1].ContentLength == 0) list.RemoveAt(list.Count - 1);
            // … den Rest oben in den Scrollback schieben.
            while (list.Count > rows)
            {
                if (_scrollback.Add(list[0].Trimmed())) FirstLineId++;
                list.RemoveAt(0);
                cursorY--;
            }
        }
        else if (rows > list.Count)
        {
            var add = rows - list.Count;
            var cols = old.Length > 0 ? old[0].Length : Columns;
            // Zeilen aus dem Scrollback zurückholen (wie xterm), sonst unten auffüllen.
            if (pullFromScrollback)
            {
                while (add > 0 && _scrollback.Count > 0)
                {
                    var line = _scrollback.RemoveLast();
                    line.Resize(cols, TermColor.Default);
                    list.Insert(0, line);
                    cursorY++;
                    add--;
                }
            }
            while (add-- > 0) list.Add(TerminalLine.Blank(cols, TermColor.Default));
        }
        cursorY = Math.Clamp(cursorY, 0, rows - 1);
        return list.ToArray();
    }

    private static TerminalLine[] NewScreen(int columns, int rows)
    {
        var lines = new TerminalLine[rows];
        for (var i = 0; i < rows; i++) lines[i] = TerminalLine.Blank(columns, TermColor.Default);
        return lines;
    }

    private static bool[] DefaultTabStops(int columns)
    {
        var stops = new bool[columns];
        for (var i = 8; i < columns; i += 8) stops[i] = true;
        return stops;
    }

    // ───────────────────────────── Text ─────────────────────────────

    /// <summary>Text zwischen zwei Positionen (Zeilenindex wie <see cref="GetLine"/>, Spalte inklusive).</summary>
    public string GetText(int startLine, int startCol, int endLine, int endCol)
    {
        if (startLine > endLine || (startLine == endLine && startCol > endCol))
        {
            (startLine, endLine) = (endLine, startLine);
            (startCol, endCol) = (endCol, startCol);
        }
        startLine = Math.Clamp(startLine, 0, TotalLines - 1);
        endLine = Math.Clamp(endLine, 0, TotalLines - 1);

        var sb = new StringBuilder();
        for (var y = startLine; y <= endLine; y++)
        {
            var line = GetLine(y);
            var from = y == startLine ? startCol : 0;
            var to = y == endLine ? Math.Min(endCol, line.Length - 1) : line.Length - 1;
            var lineSb = new StringBuilder();
            for (var x = Math.Max(0, from); x <= to; x++)
            {
                var c = line[x];
                if ((c.Flags & CellFlags.WideTail) != 0) continue;
                lineSb.Append(c.Rune == 0 ? " " : char.ConvertFromUtf32(c.Rune));
            }
            var text = line.Wrapped && y != endLine ? lineSb.ToString() : lineSb.ToString().TrimEnd(' ');
            sb.Append(text);
            if (y != endLine && !line.Wrapped) sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Inhalt des Bildschirms als Text (für Tests und Diagnose).</summary>
    public string ScreenText()
    {
        var sb = new StringBuilder();
        for (var y = 0; y < Rows; y++)
        {
            sb.Append(_screen[y].ToString());
            if (y < Rows - 1) sb.Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }
}
