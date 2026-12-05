using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using ITDesk.Terminal;
using TermMouseButton = ITDesk.Terminal.MouseButton;

namespace ITDesk.App.Controls;

/// <summary>
/// Zeichnet einen <see cref="TerminalEmulator"/> im festen Zeichenraster und leitet Tastatur, Maus
/// und Zwischenablage an die Sitzung weiter.
/// </summary>
public sealed class TerminalView : Control
{
    public static readonly StyledProperty<ITerminalConnection?> ConnectionProperty =
        AvaloniaProperty.Register<TerminalView, ITerminalConnection?>(nameof(Connection));

    public static readonly StyledProperty<double> TerminalFontSizeProperty =
        AvaloniaProperty.Register<TerminalView, double>(nameof(TerminalFontSize), 14);

    public static readonly StyledProperty<string> TerminalFontFamilyProperty =
        AvaloniaProperty.Register<TerminalView, string>(nameof(TerminalFontFamily),
            "Cascadia Mono, Consolas, Menlo, SF Mono, DejaVu Sans Mono, Liberation Mono, monospace");

    public static readonly StyledProperty<TerminalPalette> PaletteProperty =
        AvaloniaProperty.Register<TerminalView, TerminalPalette>(nameof(Palette), TerminalPalette.Default);

    /// <summary>Syntax-Hervorhebung (null = aus).</summary>
    public static readonly StyledProperty<ITDesk.Core.TextHighlighter?> HighlighterProperty =
        AvaloniaProperty.Register<TerminalView, ITDesk.Core.TextHighlighter?>(nameof(Highlighter));

    /// <summary>Markierten Text sofort kopieren (wie PuTTY).</summary>
    public static readonly StyledProperty<bool> CopyOnSelectProperty =
        AvaloniaProperty.Register<TerminalView, bool>(nameof(CopyOnSelect));

    /// <summary>Cursorform aus den Einstellungen (Programme können sie per DECSCUSR ändern).</summary>
    public static readonly StyledProperty<CursorShape> CursorStyleProperty =
        AvaloniaProperty.Register<TerminalView, CursorShape>(nameof(CursorStyle));

    /// <summary>Cursor blinkt, solange das Terminal den Fokus hat.</summary>
    public static readonly StyledProperty<bool> CursorBlinkProperty =
        AvaloniaProperty.Register<TerminalView, bool>(nameof(CursorBlink));

    /// <summary>Reaktion auf das Glockenzeichen (BEL).</summary>
    public static readonly StyledProperty<TerminalBellMode> BellModeProperty =
        AvaloniaProperty.Register<TerminalView, TerminalBellMode>(nameof(BellMode), TerminalBellMode.Visual);

    private const double Pad = 6;
    private static readonly TimeSpan BlinkInterval = TimeSpan.FromMilliseconds(530);
    private static readonly TimeSpan FlashDuration = TimeSpan.FromMilliseconds(140);
    private readonly DispatcherTimer _blinkTimer = new() { Interval = BlinkInterval };
    private bool _cursorOn = true;
    private TerminalEmulator? _bellSource;
    private long _flashUntil;
    private long _lastBell;
    private const string WordDelimiters = " \t()[]{}<>'\"|,;`";

    private TerminalPalette _palette = TerminalPalette.Default;
    private ITDesk.Core.TextHighlighter? _highlighter;
    private int[] _hlIndex = [];
    private ITDesk.Core.HighlightSpan[] _hlSpans = [];
    private readonly StringBuilder _lineText = new(256);
    private readonly Dictionary<uint, IImmutableSolidColorBrush> _brushes = [];
    private readonly Dictionary<long, (GlyphTypeface Face, ushort Glyph)> _glyphs = [];

    private ITerminalConnection? _connection;
    private FontFamily _family = FontFamily.Default;
    private GlyphTypeface? _regular;
    private GlyphTypeface? _bold;
    private double _fontSize;
    private double _cw = 8, _ch = 16, _baseline = 12;
    private int _renderQueued;

    // Ansicht: null = folgt dem Ende, sonst Kennung der obersten sichtbaren Zeile.
    private long? _viewTopId;

    // Markierung als (Zeilenkennung, Spalte)
    private (long Line, int Col)? _selStart, _selEnd;
    private bool _selecting;
    private bool _mouseReported;
    // Rechtsklick: beim Loslassen kopieren/einfügen bzw. (mit Umschalt) das Menü öffnen.
    private bool _rightPending, _rightMenu;
    private readonly ContextMenu _menu;

    public TerminalView()
    {
        Focusable = true;
        _blinkTimer.Tick += (_, _) =>
        {
            _cursorOn = !_cursorOn;
            InvalidateVisual();
        };
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);

        var copy = new MenuItem { Header = "Kopieren", InputGesture = new KeyGesture(Key.C, KeyModifiers.Control) };
        copy.Click += async (_, _) => await CopyAsync();
        var paste = new MenuItem { Header = "Einfügen", InputGesture = new KeyGesture(Key.V, KeyModifiers.Control) };
        paste.Click += async (_, _) => await PasteAsync();
        var all = new MenuItem { Header = "Alles markieren" };
        all.Click += (_, _) => SelectAll();
        var highlight = new MenuItem { Header = "Markierten Text hervorheben …" };
        highlight.Click += (_, _) =>
        {
            if (SelectedText() is { } text && text.Trim().Length > 0) HighlightRequested?.Invoke(text.Trim());
        };
        var menu = new ContextMenu { Items = { copy, paste, new Separator(), highlight, new Separator(), all } };
        menu.Opening += (_, _) =>
        {
            copy.IsEnabled = HasSelection;
            highlight.IsVisible = HighlightRequested is not null;
            highlight.IsEnabled = HasSelection && SelectedText() is { } s && s.Trim().Length is > 0 and <= 200 && !s.Contains('\n');
        };
        // Kein ContextMenu-Property: Rechtsklick kopiert/fügt ein wie in Windows Terminal und PuTTY,
        // das Menü kommt mit Umschalt+Rechtsklick oder der Menütaste.
        _menu = menu;
    }

    /// <summary>„Markierten Text hervorheben“ gewählt (Text ohne Randleerzeichen).</summary>
    public event Action<string>? HighlightRequested;

    public ITerminalConnection? Connection
    {
        get => GetValue(ConnectionProperty);
        set => SetValue(ConnectionProperty, value);
    }

    public double TerminalFontSize
    {
        get => GetValue(TerminalFontSizeProperty);
        set => SetValue(TerminalFontSizeProperty, value);
    }

    public string TerminalFontFamily
    {
        get => GetValue(TerminalFontFamilyProperty);
        set => SetValue(TerminalFontFamilyProperty, value);
    }

    public TerminalPalette Palette
    {
        get => GetValue(PaletteProperty);
        set => SetValue(PaletteProperty, value);
    }

    public ITDesk.Core.TextHighlighter? Highlighter
    {
        get => GetValue(HighlighterProperty);
        set => SetValue(HighlighterProperty, value);
    }

    public bool CopyOnSelect
    {
        get => GetValue(CopyOnSelectProperty);
        set => SetValue(CopyOnSelectProperty, value);
    }

    public CursorShape CursorStyle
    {
        get => GetValue(CursorStyleProperty);
        set => SetValue(CursorStyleProperty, value);
    }

    public bool CursorBlink
    {
        get => GetValue(CursorBlinkProperty);
        set => SetValue(CursorBlinkProperty, value);
    }

    public TerminalBellMode BellMode
    {
        get => GetValue(BellModeProperty);
        set => SetValue(BellModeProperty, value);
    }

    private TerminalEmulator? Term => _connection?.Terminal;
    private bool HasSelection => _selStart is { } a && _selEnd is { } b && a != b;

    // ───────────────────────────── Lebenszyklus ─────────────────────────────

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ConnectionProperty)
        {
            if (_connection is not null) _connection.Updated -= OnUpdated;
            _connection = change.GetNewValue<ITerminalConnection?>();
            if (_connection is not null) _connection.Updated += OnUpdated;
            AttachBell(_connection?.Terminal);
            ApplyCursorStyle();
            _viewTopId = null;
            _selStart = _selEnd = null;
            UpdateTerminalSize();
            InvalidateVisual();
            Dispatcher.UIThread.Post(() => Focus(), DispatcherPriority.Background);
        }
        else if (change.Property == TerminalFontSizeProperty || change.Property == TerminalFontFamilyProperty)
        {
            UpdateMetrics();
        }
        else if (change.Property == BoundsProperty)
        {
            UpdateTerminalSize();
        }
        else if (change.Property == PaletteProperty)
        {
            _palette = change.GetNewValue<TerminalPalette>() ?? TerminalPalette.Default;
            _brushes.Clear();
            InvalidateVisual();
        }
        else if (change.Property == CursorStyleProperty)
        {
            ApplyCursorStyle();
        }
        else if (change.Property == CursorBlinkProperty)
        {
            UpdateBlink();
        }
        else if (change.Property == HighlighterProperty)
        {
            _highlighter = change.GetNewValue<ITDesk.Core.TextHighlighter?>();
            if (_highlighter?.IsEmpty == true) _highlighter = null;
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateMetrics();
        Dispatcher.UIThread.Post(() => Focus(), DispatcherPriority.Background);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_connection is not null) _connection.Updated -= OnUpdated;
        _connection = null;
        AttachBell(null);
        _blinkTimer.Stop();
    }

    // ───────────────────────────── Cursor und Glocke ─────────────────────────────

    private void ApplyCursorStyle()
    {
        if (Term is not { } term) return;
        lock (term.SyncRoot) term.DefaultCursorShape = CursorStyle;
        InvalidateVisual();
    }

    private void UpdateBlink()
    {
        _cursorOn = true;
        _blinkTimer.Stop();
        if (CursorBlink && IsFocused) _blinkTimer.Start();
        InvalidateVisual();
    }

    private void AttachBell(TerminalEmulator? term)
    {
        if (_bellSource is not null) _bellSource.Bell -= OnBell;
        _bellSource = term;
        if (term is not null) term.Bell += OnBell;
    }

    /// <summary>BEL kommt auf dem Empfangs-Thread (innerhalb der Terminal-Sperre) – nur weiterreichen.</summary>
    private void OnBell()
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastBell) < 250) return;
        Interlocked.Exchange(ref _lastBell, now);
        Dispatcher.UIThread.Post(() =>
        {
            var mode = BellMode;
            if (mode is TerminalBellMode.Sound or TerminalBellMode.Both) SystemBell.Ring();
            if (mode is TerminalBellMode.Visual or TerminalBellMode.Both)
            {
                _flashUntil = Environment.TickCount64 + (long)FlashDuration.TotalMilliseconds;
                InvalidateVisual();
                DispatcherTimer.RunOnce(InvalidateVisual, FlashDuration + TimeSpan.FromMilliseconds(20));
            }
        });
    }

    private void OnUpdated()
    {
        if (Interlocked.Exchange(ref _renderQueued, 1) == 1) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _renderQueued, 0);
            InvalidateVisual();
        }, DispatcherPriority.Render);
    }

    private void UpdateMetrics()
    {
        _family = new FontFamily(TerminalFontFamily);
        _fontSize = Math.Clamp(TerminalFontSize, 6, 48);
        _regular = new Typeface(_family).GlyphTypeface;
        _bold = new Typeface(_family, FontStyle.Normal, FontWeight.Bold).GlyphTypeface;
        _glyphs.Clear();

        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var m = _regular.Metrics;
        var scale = _fontSize / m.DesignEmHeight;
        var ascent = Math.Abs(m.Ascent) * scale;
        var descent = Math.Abs(m.Descent) * scale;

        var advance = _fontSize * 0.6;
        if (_regular.CharacterToGlyphMap.TryGetGlyph('M', out var g) && _regular.TryGetHorizontalGlyphAdvance(g, out var adv))
            advance = adv * scale;

        _cw = Math.Max(1, Math.Round(advance * scaling) / scaling);
        _ch = Math.Max(1, Math.Ceiling((ascent + descent) * 1.05 * scaling) / scaling);
        _baseline = Math.Round(((_ch - ascent - descent) / 2 + ascent) * scaling) / scaling;

        UpdateTerminalSize();
        InvalidateVisual();
    }

    private void UpdateTerminalSize()
    {
        if (_connection is null || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var cols = Math.Max(2, (int)((Bounds.Width - 2 * Pad) / _cw));
        var rows = Math.Max(1, (int)((Bounds.Height - 2 * Pad) / _ch));
        var t = _connection.Terminal;
        if (cols != t.Columns || rows != t.Rows) _connection.ResizeTerminal(cols, rows);
    }

    // ───────────────────────────── Zeichnen ─────────────────────────────

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(Brush(_palette.Background), bounds);
        var term = Term;
        if (term is null || _regular is null) return;

        lock (term.SyncRoot)
        {
            var rows = term.Rows;
            var cols = term.Columns;
            var top = TopLine(term);
            var sel = NormalizedSelection(term);
            var runChars = new StringBuilder(256);
            var runGlyphs = new List<GlyphInfo>(256);

            for (var row = 0; row < rows; row++)
            {
                var lineIndex = top + row;
                if (lineIndex >= term.TotalLines) break;
                var line = term.GetLine(lineIndex);
                var y = Pad + row * _ch;
                PrepareHighlight(line, cols);

                // Hintergründe
                var runStart = 0;
                uint runBg = 0;
                for (var x = 0; x <= cols; x++)
                {
                    var bg = x < cols ? CellColors(line[x], IsSelected(sel, lineIndex, x), x).Bg : 0u;
                    if (x == cols || bg != runBg)
                    {
                        if (x > runStart && runBg != (0xFF000000 | _palette.Background))
                            context.FillRectangle(Brush(runBg), new Rect(Pad + runStart * _cw, y, (x - runStart) * _cw, _ch));
                        runStart = x;
                        runBg = bg;
                    }
                }

                // Text
                GlyphTypeface? runFace = null;
                uint runFg = 0;
                CellFlags runDeco = 0;
                var runX = 0;
                var runEnd = 0;

                void Flush()
                {
                    if (runGlyphs.Count > 0 && runFace is not null)
                    {
                        using var glyphRun = new GlyphRun(runFace, _fontSize, runChars.ToString().AsMemory(), runGlyphs.ToArray(), new Point(Pad + runX * _cw, y + _baseline));
                        context.DrawGlyphRun(Brush(runFg), glyphRun);
                    }
                    if ((runDeco & (CellFlags.Underline | CellFlags.Strike)) != 0 && runEnd > runX)
                    {
                        var pen = new Pen(Brush(runFg), Math.Max(1, _fontSize / 14));
                        if ((runDeco & CellFlags.Underline) != 0)
                            context.DrawLine(pen, new Point(Pad + runX * _cw, y + _ch - 1.5), new Point(Pad + runEnd * _cw, y + _ch - 1.5));
                        if ((runDeco & CellFlags.Strike) != 0)
                            context.DrawLine(pen, new Point(Pad + runX * _cw, y + _ch / 2), new Point(Pad + runEnd * _cw, y + _ch / 2));
                    }
                    runChars.Clear();
                    runGlyphs.Clear();
                    runFace = null;
                    runDeco = 0;
                }

                for (var x = 0; x < cols; x++)
                {
                    var cell = line[x];
                    if ((cell.Flags & CellFlags.WideTail) != 0) continue;
                    var width = (cell.Flags & CellFlags.Wide) != 0 ? 2 : 1;
                    var hl = HighlightAt(x);
                    var deco = cell.Flags & (CellFlags.Underline | CellFlags.Strike);
                    if (hl is { Underline: true }) deco |= CellFlags.Underline;
                    var visible = cell.Rune is not (0 or ' ') && (cell.Flags & CellFlags.Hidden) == 0;

                    if (!visible && deco == 0)
                    {
                        Flush();
                        continue;
                    }

                    var fg = CellColors(cell, IsSelected(sel, lineIndex, x), x).Fg;
                    var bold = (cell.Flags & CellFlags.Bold) != 0 || hl is { Bold: true };
                    var (face, glyph) = visible ? Glyph(cell.Rune, bold) : (runFace ?? _regular, (ushort)0);

                    if (runGlyphs.Count > 0 || runDeco != 0)
                    {
                        if (face != runFace || fg != runFg || deco != runDeco || x != runEnd) Flush();
                    }
                    if (runGlyphs.Count == 0 && runDeco == 0)
                    {
                        runFace = face;
                        runFg = fg;
                        runDeco = deco;
                        runX = x;
                    }
                    if (visible)
                    {
                        runGlyphs.Add(new GlyphInfo(glyph, runChars.Length, width * _cw));
                        runChars.Append(char.ConvertFromUtf32(cell.Rune));
                    }
                    else
                    {
                        // Leerzeichen mit Unterstreichung: nur Abstand
                        runGlyphs.Add(new GlyphInfo(Glyph(' ', false).Index, runChars.Length, width * _cw));
                        runChars.Append(' ');
                    }
                    runEnd = x + width;
                }
                Flush();
            }

            DrawCursor(context, term, top);
        }

        if (Environment.TickCount64 < _flashUntil)
            context.FillRectangle(Brush(0x38000000 | _palette.Foreground), bounds);
    }

    private void DrawCursor(DrawingContext context, TerminalEmulator term, int top)
    {
        if (!term.CursorVisible) return;
        var row = term.ScrollbackCount + term.CursorY - top;
        if (row < 0 || row >= term.Rows) return;

        var line = term.GetScreenLine(term.CursorY);
        var cell = line[term.CursorX];
        var width = (cell.Flags & CellFlags.Wide) != 0 ? 2 : 1;
        var rect = new Rect(Pad + term.CursorX * _cw, Pad + row * _ch, width * _cw, _ch);
        var brush = Brush(0xFF000000 | _palette.Cursor);

        if (!IsFocused)
        {
            context.DrawRectangle(null, new Pen(brush, 1), rect.Deflate(0.5));
            return;
        }
        if (CursorBlink && !_cursorOn) return;

        switch (term.CursorShape)
        {
            case CursorShape.Bar:
                context.FillRectangle(brush, rect.WithWidth(Math.Max(2, _cw / 6)));
                break;
            case CursorShape.Underline:
                context.FillRectangle(brush, new Rect(rect.X, rect.Bottom - 2, rect.Width, 2));
                break;
            default:
                context.FillRectangle(brush, rect);
                if (cell.Rune is not (0 or ' '))
                {
                    var (face, glyph) = Glyph(cell.Rune, (cell.Flags & CellFlags.Bold) != 0);
                    using var run = new GlyphRun(face, _fontSize, char.ConvertFromUtf32(cell.Rune).AsMemory(),
                        [new GlyphInfo(glyph, 0, width * _cw)], new Point(rect.X, rect.Y + _baseline));
                    context.DrawGlyphRun(Brush(0xFF000000 | _palette.Background), run);
                }
                break;
        }
    }

    /// <summary>Zeilentext (eine Spalte = ein Zeichen) durch die Hervorhebungsregeln schicken.</summary>
    private void PrepareHighlight(TerminalLine line, int cols)
    {
        _hlSpans = [];
        if (_highlighter is null) return;
        if (_hlIndex.Length < cols) _hlIndex = new int[cols];
        Array.Fill(_hlIndex, -1, 0, cols);
        _lineText.Clear();
        for (var x = 0; x < cols; x++)
        {
            var r = line[x].Rune;
            _lineText.Append(r is 0 ? ' ' : r <= 0xFFFF ? (char)r : '\uFFFD');
        }
        _hlSpans = _highlighter.Match(_lineText.ToString());
        for (var i = 0; i < _hlSpans.Length; i++)
        {
            var s = _hlSpans[i];
            for (var x = s.Start; x < s.Start + s.Length && x < cols; x++) _hlIndex[x] = i;
        }
    }

    private ITDesk.Core.HighlightSpan? HighlightAt(int x) =>
        _hlSpans.Length > 0 && x < _hlIndex.Length && _hlIndex[x] >= 0 ? _hlSpans[_hlIndex[x]] : null;

    private (uint Fg, uint Bg) CellColors(in Cell cell, bool selected, int x = -1)
    {
        var hl = x >= 0 ? HighlightAt(x) : null;
        var bold = (cell.Flags & CellFlags.Bold) != 0;
        // Hervorhebung färbt nur Text in Standardfarben – was der Server selbst einfärbt, bleibt unverändert.
        var fg = hl?.Foreground is { } hf && cell.Foreground.IsDefault ? hf : _palette.Resolve(cell.Foreground, true, bold);
        var bg = hl?.Background is { } hb && cell.Background.IsDefault ? hb : _palette.Resolve(cell.Background, false, false);
        if ((cell.Flags & CellFlags.Inverse) != 0) (fg, bg) = (bg, fg);
        if (selected) bg = _palette.Selection;
        var alpha = (cell.Flags & CellFlags.Faint) != 0 ? 0x99000000u : 0xFF000000u;
        return (alpha | fg, 0xFF000000 | bg);
    }

    private IImmutableSolidColorBrush Brush(uint argb)
    {
        if ((argb & 0xFF000000) == 0) argb |= 0xFF000000;
        if (!_brushes.TryGetValue(argb, out var brush))
        {
            if (_brushes.Count > 512) _brushes.Clear();
            _brushes[argb] = brush = new ImmutableSolidColorBrush(Color.FromUInt32(argb));
        }
        return brush;
    }

    private (GlyphTypeface Face, ushort Index) Glyph(int cp, bool bold)
    {
        var key = (long)cp | (bold ? 1L << 32 : 0);
        if (_glyphs.TryGetValue(key, out var hit)) return hit;

        var primary = (bold ? _bold : _regular) ?? _regular!;
        (GlyphTypeface, ushort) result;
        if (primary.CharacterToGlyphMap.TryGetGlyph(cp, out var g) && g != 0)
        {
            result = (primary, g);
        }
        else if (FontManager.Current.TryMatchCharacter(cp, FontStyle.Normal, bold ? FontWeight.Bold : FontWeight.Normal, FontStretch.Normal,
                     _family, CultureInfo.CurrentUICulture, out var fallback)
                 && fallback.GlyphTypeface.CharacterToGlyphMap.TryGetGlyph(cp, out var fg) && fg != 0)
        {
            result = (fallback.GlyphTypeface, fg);
        }
        else
        {
            primary.CharacterToGlyphMap.TryGetGlyph('?', out var q);
            result = (primary, q);
        }

        if (_glyphs.Count > 4096) _glyphs.Clear();
        _glyphs[key] = result;
        return result;
    }

    // ───────────────────────────── Scrollen ─────────────────────────────

    private int TopLine(TerminalEmulator term)
    {
        var max = term.ScrollbackCount;
        if (_viewTopId is not { } id) return max;
        var index = (int)Math.Clamp(id - term.FirstLineId, 0, max);
        if (index >= max) _viewTopId = null;
        return index;
    }

    private void ScrollBy(int lines)
    {
        var term = Term;
        if (term is null) return;
        lock (term.SyncRoot)
        {
            var top = Math.Clamp(TopLine(term) + lines, 0, term.ScrollbackCount);
            _viewTopId = top >= term.ScrollbackCount ? null : term.FirstLineId + top;
        }
        InvalidateVisual();
    }

    private void ScrollToBottom()
    {
        if (_viewTopId is null) return;
        _viewTopId = null;
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var term = Term;
        if (term is null) return;

        if ((e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            TerminalFontSize = Math.Clamp(TerminalFontSize + (e.Delta.Y > 0 ? 1 : -1), 8, 32);
            e.Handled = true;
            return;
        }

        var steps = (int)Math.Round(e.Delta.Y * 3);
        if (steps == 0) steps = Math.Sign(e.Delta.Y);
        if (steps == 0) return;

        bool alt;
        MouseTracking tracking;
        bool sgr, appCursor;
        lock (term.SyncRoot)
        {
            alt = term.IsAlternateScreen;
            tracking = term.MouseTracking;
            sgr = term.SgrMouse;
            appCursor = term.ApplicationCursorKeys;
        }

        if (tracking != MouseTracking.None && (e.KeyModifiers & KeyModifiers.Shift) == 0)
        {
            var (col, row) = CellAt(e.GetPosition(this));
            var button = steps > 0 ? TermMouseButton.WheelUp : TermMouseButton.WheelDown;
            for (var i = 0; i < Math.Abs(steps); i++)
                if (TerminalInput.EncodeMouse(button, false, false, col, row, Modifiers(e.KeyModifiers), sgr) is { } s) _connection!.SendInput(s);
        }
        else if (alt)
        {
            // Alternativer Bildschirm (less, man, vim): Mausrad als Pfeiltasten
            var key = steps > 0 ? TerminalKey.Up : TerminalKey.Down;
            var seq = TerminalInput.EncodeKey(key, TerminalModifiers.None, appCursor)!;
            _connection!.SendInput(string.Concat(Enumerable.Repeat(seq, Math.Abs(steps))));
        }
        else
        {
            ScrollBy(-steps);
        }
        e.Handled = true;
    }

    // ───────────────────────────── Maus & Markierung ─────────────────────────────

    private (int Col, int Row) CellAt(Point p)
    {
        var term = Term!;
        var col = Math.Clamp((int)((p.X - Pad) / _cw), 0, term.Columns - 1);
        var row = Math.Clamp((int)((p.Y - Pad) / _ch), 0, term.Rows - 1);
        return (col, row);
    }

    private (long Line, int Col) SelectionPoint(TerminalEmulator term, Point p)
    {
        var (col, row) = CellAt(p);
        return (term.FirstLineId + TopLine(term) + row, col);
    }

    private ((int Line, int Col) Start, (int Line, int Col) End)? NormalizedSelection(TerminalEmulator term)
    {
        if (_selStart is not { } a || _selEnd is not { } b || a == b) return null;
        if (b.Line < a.Line || (b.Line == a.Line && b.Col < a.Col)) (a, b) = (b, a);
        return (((int)(a.Line - term.FirstLineId), a.Col), ((int)(b.Line - term.FirstLineId), b.Col));
    }

    private static bool IsSelected(((int Line, int Col) Start, (int Line, int Col) End)? sel, int line, int col)
    {
        if (sel is not { } s) return false;
        if (line < s.Start.Line || line > s.End.Line) return false;
        if (line == s.Start.Line && col < s.Start.Col) return false;
        if (line == s.End.Line && col > s.End.Col) return false;
        return true;
    }

    private bool ReportMouse(PointerEventArgs e, TermMouseButton button, bool release, bool motion)
    {
        var term = Term;
        if (term is null || (e.KeyModifiers & KeyModifiers.Shift) != 0) return false;
        MouseTracking tracking;
        bool sgr;
        lock (term.SyncRoot)
        {
            tracking = term.MouseTracking;
            sgr = term.SgrMouse;
        }
        if (tracking == MouseTracking.None) return false;
        if (motion && tracking == MouseTracking.Click) return true;
        if (motion && tracking == MouseTracking.Drag && button == TermMouseButton.None) return true;
        var (col, row) = CellAt(e.GetPosition(this));
        if (TerminalInput.EncodeMouse(button, release, motion, col, row, Modifiers(e.KeyModifiers), sgr) is { } s) _connection!.SendInput(s);
        return true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var term = Term;
        if (term is null) return;
        var props = e.GetCurrentPoint(this).Properties;

        var shiftDown = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        if (props.IsRightButtonPressed && (term.MouseTracking == MouseTracking.None || shiftDown))
        {
            // Erst beim Loslassen handeln, sonst löst das Loslassen gleich einen Menüpunkt aus.
            _rightPending = true;
            _rightMenu = shiftDown;
            e.Handled = true;
            return;
        }
        var button = props.IsLeftButtonPressed ? TermMouseButton.Left : props.IsMiddleButtonPressed ? TermMouseButton.Middle : TermMouseButton.Right;
        if (ReportMouse(e, button, release: false, motion: false))
        {
            _mouseReported = true;
            e.Handled = true;
            return;
        }

        if (props.IsMiddleButtonPressed)
        {
            _ = PasteAsync();
            e.Handled = true;
            return;
        }
        if (!props.IsLeftButtonPressed) return;

        lock (term.SyncRoot)
        {
            var p = SelectionPoint(term, e.GetPosition(this));
            if (e.ClickCount == 2) SelectWord(term, p);
            else if (e.ClickCount >= 3)
            {
                _selStart = (p.Line, 0);
                _selEnd = (p.Line, term.Columns - 1);
            }
            else
            {
                _selStart = _selEnd = p;
                _selecting = true;
                e.Pointer.Capture(this);
            }
        }
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var term = Term;
        if (term is null) return;

        if (_mouseReported || (term.MouseTracking != MouseTracking.None && (e.KeyModifiers & KeyModifiers.Shift) == 0))
        {
            var props = e.GetCurrentPoint(this).Properties;
            var button = props.IsLeftButtonPressed ? TermMouseButton.Left : props.IsMiddleButtonPressed ? TermMouseButton.Middle
                : props.IsRightButtonPressed ? TermMouseButton.Right : TermMouseButton.None;
            ReportMouse(e, button, release: false, motion: true);
            return;
        }

        if (!_selecting) return;
        var pos = e.GetPosition(this);
        if (pos.Y < 0) ScrollBy(-1);
        else if (pos.Y > Bounds.Height) ScrollBy(1);
        lock (term.SyncRoot) _selEnd = SelectionPoint(term, pos);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_rightPending && e.InitialPressMouseButton == Avalonia.Input.MouseButton.Right)
        {
            _rightPending = false;
            e.Handled = true;
            if (_rightMenu) _menu.Open(this);
            else if (HasSelection) CopyAndClearSelection();
            else _ = PasteAsync();
            return;
        }
        if (_mouseReported)
        {
            _mouseReported = false;
            var button = e.InitialPressMouseButton switch
            {
                Avalonia.Input.MouseButton.Middle => TermMouseButton.Middle,
                Avalonia.Input.MouseButton.Right => TermMouseButton.Right,
                _ => TermMouseButton.Left,
            };
            ReportMouse(e, button, release: true, motion: false);
            return;
        }
        if (_selecting)
        {
            _selecting = false;
            e.Pointer.Capture(null);
            if (CopyOnSelect && HasSelection) _ = CopyAsync();
        }
    }

    private void SelectWord(TerminalEmulator term, (long Line, int Col) p)
    {
        var line = term.GetLine((int)(p.Line - term.FirstLineId));
        bool IsWordChar(int x) => line[x].Rune is not 0 && !WordDelimiters.Contains((char)line[x].Rune);
        if (!IsWordChar(p.Col))
        {
            _selStart = _selEnd = p;
            return;
        }
        var start = p.Col;
        var end = p.Col;
        while (start > 0 && IsWordChar(start - 1)) start--;
        while (end < term.Columns - 1 && IsWordChar(end + 1)) end++;
        _selStart = (p.Line, start);
        _selEnd = (p.Line, end);
    }

    private void SelectAll()
    {
        var term = Term;
        if (term is null) return;
        lock (term.SyncRoot)
        {
            _selStart = (term.FirstLineId, 0);
            _selEnd = (term.FirstLineId + term.TotalLines - 1, term.Columns - 1);
        }
        InvalidateVisual();
    }

    private string? SelectedText()
    {
        var term = Term;
        if (term is null) return null;
        lock (term.SyncRoot)
        {
            if (NormalizedSelection(term) is not { } s) return null;
            return term.GetText(s.Start.Line, s.Start.Col, s.End.Line, s.End.Col);
        }
    }

    /// <summary>Markierung kopieren und aufheben (Strg+C, Rechtsklick).</summary>
    private void CopyAndClearSelection()
    {
        _ = CopyAsync();
        _selStart = _selEnd = null;
        InvalidateVisual();
    }

    private async Task CopyAsync()
    {
        if (SelectedText() is not { Length: > 0 } text) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }

    private async Task PasteAsync()
    {
        var term = Term;
        if (term is null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var text = await clipboard.TryGetTextAsync();
        if (string.IsNullOrEmpty(text)) return;
        bool bracketed;
        lock (term.SyncRoot) bracketed = term.BracketedPaste;
        ScrollToBottom();
        _connection?.SendInput(TerminalInput.EncodePaste(text, bracketed));
    }

    // ───────────────────────────── Tastatur ─────────────────────────────

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (Term is { FocusReporting: true }) _connection?.SendInput("\e[I");
        UpdateBlink();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        if (Term is { FocusReporting: true }) _connection?.SendInput("\e[O");
        UpdateBlink();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var term = Term;
        if (term is null || e.Handled) return;
        if (CursorBlink) UpdateBlink();

        var ctrl = (e.KeyModifiers & KeyModifiers.Control) != 0;
        var shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        var alt = (e.KeyModifiers & KeyModifiers.Alt) != 0;

        // Eigene Kürzel wie unter Windows üblich: Strg+V fügt ein, Strg+C kopiert eine Markierung
        // (ohne Markierung bleibt Strg+C der Abbruch). Dazu die Terminal-Klassiker Strg+Umschalt+C/V und Strg/Umschalt+Einfg.
        if (e.Key == Key.Apps && !ctrl && !alt) { _menu.Open(this); e.Handled = true; return; }
        if (ctrl && shift && !alt && e.Key == Key.C) { _ = CopyAsync(); e.Handled = true; return; }
        if ((ctrl && !alt && e.Key == Key.V) || (shift && !ctrl && !alt && e.Key == Key.Insert)) { _ = PasteAsync(); e.Handled = true; return; }
        if (ctrl && !alt && e.Key == Key.Insert && !shift) { _ = CopyAsync(); e.Handled = true; return; }
        if (ctrl && !shift && !alt && e.Key == Key.C && HasSelection)
        {
            CopyAndClearSelection();
            e.Handled = true;
            return;
        }
        if (shift && !ctrl && !alt && e.Key is Key.PageUp or Key.PageDown && !term.IsAlternateScreen)
        {
            ScrollBy(e.Key == Key.PageUp ? -term.Rows + 1 : term.Rows - 1);
            e.Handled = true;
            return;
        }

        string? seq = null;
        var key = MapKey(e.Key);
        if (key != TerminalKey.None)
        {
            bool appCursor;
            lock (term.SyncRoot) appCursor = term.ApplicationCursorKeys;
            seq = TerminalInput.EncodeKey(key, Modifiers(e.KeyModifiers), appCursor);
        }
        else if (ctrl && !alt && KeyToChar(e.Key) is { } c)
        {
            // Strg+Alt = AltGr (z. B. @ € { } auf deutscher Tastatur) bleibt Texteingabe.
            seq = TerminalInput.EncodeControl(c, false);
        }
        else if (alt && !ctrl && e.KeySymbol is { Length: > 0 } sym && !char.IsControl(sym[0]))
        {
            seq = "\e" + sym;
        }
        else if (e.Key is Key.LeftAlt or Key.RightAlt)
        {
            e.Handled = true; // verhindert, dass Alt das Menü aktiviert
            return;
        }

        if (seq is null) return;
        Send(seq);
        e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.Key is Key.LeftAlt or Key.RightAlt or Key.F10) e.Handled = true;
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (e.Handled || string.IsNullOrEmpty(e.Text) || _connection is null) return;
        if (e.Text.Any(ch => ch < 0x20 || ch == 0x7F)) return;
        Send(e.Text);
        e.Handled = true;
    }

    private void Send(string text)
    {
        ScrollToBottom();
        if (_selStart is not null && !_selecting)
        {
            _selStart = _selEnd = null;
            InvalidateVisual();
        }
        _connection?.SendInput(text);
    }

    private static TerminalModifiers Modifiers(KeyModifiers m)
    {
        var r = TerminalModifiers.None;
        if ((m & KeyModifiers.Shift) != 0) r |= TerminalModifiers.Shift;
        if ((m & KeyModifiers.Alt) != 0) r |= TerminalModifiers.Alt;
        if ((m & KeyModifiers.Control) != 0) r |= TerminalModifiers.Control;
        return r;
    }

    private static TerminalKey MapKey(Key key) => key switch
    {
        Key.Enter => TerminalKey.Enter,
        Key.Back => TerminalKey.Backspace,
        Key.Tab => TerminalKey.Tab,
        Key.Escape => TerminalKey.Escape,
        Key.Up => TerminalKey.Up,
        Key.Down => TerminalKey.Down,
        Key.Left => TerminalKey.Left,
        Key.Right => TerminalKey.Right,
        Key.Home => TerminalKey.Home,
        Key.End => TerminalKey.End,
        Key.Insert => TerminalKey.Insert,
        Key.Delete => TerminalKey.Delete,
        Key.PageUp => TerminalKey.PageUp,
        Key.PageDown => TerminalKey.PageDown,
        >= Key.F1 and <= Key.F12 => TerminalKey.F1 + (key - Key.F1),
        _ => TerminalKey.None,
    };

    private static char? KeyToChar(Key key) => key switch
    {
        >= Key.A and <= Key.Z => (char)('a' + (key - Key.A)),
        Key.Space => ' ',
        >= Key.D2 and <= Key.D8 => (char)('2' + (key - Key.D2)),
        Key.OemOpenBrackets => '[',
        Key.OemCloseBrackets => ']',
        Key.OemPipe or Key.OemBackslash => '\\',
        Key.OemMinus => '_',
        _ => null,
    };
}
