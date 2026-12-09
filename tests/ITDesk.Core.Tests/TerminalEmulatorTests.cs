using System.Text;
using ITDesk.Terminal;

namespace ITDesk.Core.Tests;

public class TerminalEmulatorTests
{
    private static TerminalEmulator Term(int cols = 10, int rows = 4, string input = "")
    {
        var t = new TerminalEmulator(cols, rows, scrollback: 100);
        t.Feed(input);
        return t;
    }

    [Fact]
    public void PrintsTextAndMovesCursor()
    {
        var t = Term(input: "Hallo");
        Assert.Equal("Hallo", t.ScreenText());
        Assert.Equal((5, 0), (t.CursorX, t.CursorY));
    }

    [Fact]
    public void CrLfStartsNewLine()
    {
        var t = Term(input: "ab\r\ncd");
        Assert.Equal("ab\ncd", t.ScreenText());
    }

    [Fact]
    public void AutoWrapIsDeferredUntilNextChar()
    {
        var t = Term(cols: 5, input: "12345");
        Assert.Equal((4, 0), (t.CursorX, t.CursorY));
        t.Feed("6");
        Assert.Equal("12345\n6", t.ScreenText());
        Assert.True(t.GetScreenLine(0).Wrapped);
    }

    [Fact]
    public void ScrollingMovesLinesToScrollback()
    {
        var t = Term(rows: 2, input: "a\r\nb\r\nc\r\nd");
        Assert.Equal("c\nd", t.ScreenText());
        Assert.Equal(2, t.ScrollbackCount);
        Assert.Equal("a", t.GetLine(0).ToString());
        Assert.Equal("b", t.GetLine(1).ToString());
    }

    [Fact]
    public void ScrollbackLimitDropsOldestAndKeepsIdsStable()
    {
        var t = new TerminalEmulator(10, 1, scrollback: 2);
        t.Feed("a\r\nb\r\nc\r\nd");
        Assert.Equal(2, t.ScrollbackCount);
        Assert.Equal("b", t.GetLine(0).ToString());
        Assert.Equal(1, t.FirstLineId);
    }

    [Fact]
    public void CursorPositionAndErase()
    {
        var t = Term(input: "xxxxxxxxxx\r\nyyyyyyyyyy\e[1;3H\e[K\e[2;5H\e[1K");
        Assert.Equal("xx\n     yyyyy", t.ScreenText());
    }

    [Fact]
    public void EraseDisplayAllKeepsContentInScrollback()
    {
        var t = Term(input: "abc\r\ndef\e[2J");
        Assert.Equal("", t.ScreenText());
        Assert.Equal("abc", t.GetLine(0).ToString());
    }

    [Fact]
    public void SgrColors()
    {
        var t = Term(input: "\e[1;31mR\e[38;5;200mP\e[48;2;1;2;3mT\e[38:2::10:20:30mC\e[0mN");
        var line = t.GetScreenLine(0);
        Assert.Equal(TermColor.Indexed(1), line[0].Foreground);
        Assert.True(line[0].Flags.HasFlag(CellFlags.Bold));
        Assert.Equal(TermColor.Indexed(200), line[1].Foreground);
        Assert.Equal(TermColor.Rgb(1, 2, 3), line[2].Background);
        Assert.Equal(TermColor.Rgb(10, 20, 30), line[3].Foreground);
        Assert.Equal(TermColor.Default, line[4].Foreground);
        Assert.Equal(CellFlags.None, line[4].Flags);
    }

    [Fact]
    public void Utf8AndWideCharacters()
    {
        var t = Term();
        t.Feed(Encoding.UTF8.GetBytes("ä€日x"));
        var line = t.GetScreenLine(0);
        Assert.Equal('ä', line[0].Rune);
        Assert.Equal('€', line[1].Rune);
        Assert.Equal('日', line[2].Rune);
        Assert.True(line[3].Flags.HasFlag(CellFlags.WideTail));
        Assert.Equal('x', line[4].Rune);
        Assert.Equal(5, t.CursorX);
    }

    [Fact]
    public void Utf8SplitAcrossFeeds()
    {
        var t = Term();
        var bytes = Encoding.UTF8.GetBytes("ö");
        t.Feed(bytes.AsSpan(0, 1));
        t.Feed(bytes.AsSpan(1));
        Assert.Equal("ö", t.ScreenText());
    }

    [Fact]
    public void AlternateScreenRestoresMainScreen()
    {
        var t = Term(input: "main");
        t.Feed("\e[?1049h\e[Hvim\e[2;2H");
        Assert.True(t.IsAlternateScreen);
        Assert.Equal("vim", t.ScreenText());
        t.Feed("\e[?1049l");
        Assert.False(t.IsAlternateScreen);
        Assert.Equal("main", t.ScreenText());
        Assert.Equal((4, 0), (t.CursorX, t.CursorY));
    }

    [Fact]
    public void ScrollRegion()
    {
        var t = Term(rows: 4, input: "1\r\n2\r\n3\r\n4\e[2;3r\e[3;1H\n");
        Assert.Equal("1\n3\n\n4", t.ScreenText());
        Assert.Equal(0, t.ScrollbackCount);
    }

    [Fact]
    public void InsertAndDeleteCharacters()
    {
        var t = Term(input: "abcdef\e[1;2H\e[2@");
        Assert.Equal("a  bcdef", t.ScreenText());
        t.Feed("\e[3P");
        Assert.Equal("acdef", t.ScreenText());
    }

    [Fact]
    public void InsertAndDeleteLines()
    {
        var t = Term(input: "1\r\n2\r\n3\e[2;1H\e[L");
        Assert.Equal("1\n\n2\n3", t.ScreenText());
        t.Feed("\e[2M");
        Assert.Equal("1\n3", t.ScreenText());
    }

    [Fact]
    public void RespondsToCursorPositionReport()
    {
        var t = Term(input: "\e[3;7H");
        string? response = null;
        t.Response += b => response = Encoding.ASCII.GetString(b);
        t.Feed("\e[6n");
        Assert.Equal("\e[3;7R", response);
    }

    [Fact]
    public void OscSetsTitle()
    {
        var t = Term();
        t.Feed("\e]0;user@host: ~\a");
        Assert.Equal("user@host: ~", t.Title);
        t.Feed("\e]2;Zweiter\e\\x");
        Assert.Equal("Zweiter", t.Title);
        Assert.Equal("x", t.ScreenText());
    }

    [Fact]
    public void IgnoresDcsAndUnknownSequences()
    {
        var t = Term(input: "\eP1$r0m\e\\a\e[?999hb\e[5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5;5mc");
        Assert.Equal("abc", t.ScreenText());
    }

    [Fact]
    public void DecLineDrawing()
    {
        var t = Term(input: "\e(0lqk\e(Bq");
        Assert.Equal("┌─┐q", t.ScreenText());
    }

    [Fact]
    public void TabStops()
    {
        var t = Term(cols: 20, input: "a\tb");
        Assert.Equal(9, t.CursorX);
    }

    [Fact]
    public void ResizeShrinkPushesToScrollbackAndGrowPullsBack()
    {
        var t = Term(rows: 4, input: "1\r\n2\r\n3\r\n4");
        t.Resize(10, 2);
        Assert.Equal("3\n4", t.ScreenText());
        Assert.Equal(2, t.ScrollbackCount);
        Assert.Equal(1, t.CursorY);
        t.Resize(10, 4);
        Assert.Equal("1\n2\n3\n4", t.ScreenText());
        Assert.Equal(0, t.ScrollbackCount);
        Assert.Equal(3, t.CursorY);
    }

    [Fact]
    public void ResizeKeepsCursorInBounds()
    {
        var t = Term(cols: 10, rows: 4, input: "\e[4;10H");
        t.Resize(5, 2);
        Assert.True(t.CursorX < 5 && t.CursorY < 2);
        t.Feed("xyz");
    }

    [Fact]
    public void ResizeWhileOnAlternateScreen()
    {
        var t = Term(rows: 4, input: "1\r\n2\e[?1049hx");
        t.Resize(8, 6);
        Assert.True(t.IsAlternateScreen);
        t.Feed("\e[?1049l");
        Assert.False(t.IsAlternateScreen);
        Assert.Contains("2", t.ScreenText());
    }

    [Fact]
    public void GetTextJoinsWrappedLines()
    {
        var t = Term(cols: 5, input: "abcdefg\r\nhi");
        Assert.Equal("abcdefg\nhi", t.GetText(0, 0, 2, 4));
    }

    [Fact]
    public void FuzzDoesNotThrow()
    {
        var rnd = new Random(42);
        var t = new TerminalEmulator(30, 8, 50);
        var buf = new byte[4096];
        for (var i = 0; i < 300; i++)
        {
            rnd.NextBytes(buf);
            for (var j = 0; j < buf.Length; j++) if (rnd.Next(8) == 0) buf[j] = 0x1B;
            t.Feed(buf);
            if (i % 50 == 0) t.Resize(rnd.Next(2, 60), rnd.Next(1, 20));
        }
    }

    [Theory]
    [InlineData("\e")]
    [InlineData("\e[")]
    public void EndlessIntermediatesStayCheap(string prefix)
    {
        // Ein Server darf mit endlosen Zwischenzeichen keinen quadratischen Aufwand erzeugen.
        var t = Term();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        t.Feed(prefix + new string(' ', 1_000_000));
        t.Feed("Xok");
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Dauer {sw.Elapsed}");
        Assert.EndsWith("ok", t.ScreenText());
    }

    [Fact]
    public void ShortIntermediatesStillWork()
    {
        // ESC ( 0 schaltet Liniengrafik ein, CSI SP q setzt die Cursorform.
        var t = Term(input: "\e(0q\e(B");
        Assert.Equal("─", t.ScreenText());
        t.Feed("\e[2 q");
        Assert.Equal(CursorShape.Block, t.CursorShape);
    }
}

public class TerminalInputTests
{
    [Theory]
    [InlineData(TerminalKey.Up, TerminalModifiers.None, false, "\e[A")]
    [InlineData(TerminalKey.Up, TerminalModifiers.None, true, "\eOA")]
    [InlineData(TerminalKey.Right, TerminalModifiers.Control, false, "\e[1;5C")]
    [InlineData(TerminalKey.Delete, TerminalModifiers.None, false, "\e[3~")]
    [InlineData(TerminalKey.F1, TerminalModifiers.None, false, "\eOP")]
    [InlineData(TerminalKey.F12, TerminalModifiers.Shift, false, "\e[24;2~")]
    [InlineData(TerminalKey.Backspace, TerminalModifiers.None, false, "\x7f")]
    [InlineData(TerminalKey.Tab, TerminalModifiers.Shift, false, "\e[Z")]
    public void EncodesKeys(TerminalKey key, TerminalModifiers mods, bool app, string expected) =>
        Assert.Equal(expected, TerminalInput.EncodeKey(key, mods, app));

    [Fact]
    public void EncodesControlCharacters()
    {
        Assert.Equal("\x03", TerminalInput.EncodeControl('c', false));
        Assert.Equal("\e\x04", TerminalInput.EncodeControl('D', true));
        Assert.Null(TerminalInput.EncodeControl('ö', false));
    }

    [Fact]
    public void PasteNormalizesNewlinesAndStripsEndMarker()
    {
        Assert.Equal("a\rb\rc", TerminalInput.EncodePaste("a\r\nb\nc", false));
        Assert.Equal("\e[200~ab\e[201~", TerminalInput.EncodePaste("a\e[201~b", true));
    }

    [Fact]
    public void EncodesSgrMouse()
    {
        Assert.Equal("\e[<0;5;3M", TerminalInput.EncodeMouse(MouseButton.Left, false, false, 4, 2, TerminalModifiers.None, true));
        Assert.Equal("\e[<0;5;3m", TerminalInput.EncodeMouse(MouseButton.Left, true, false, 4, 2, TerminalModifiers.None, true));
        Assert.Equal("\e[<64;1;1M", TerminalInput.EncodeMouse(MouseButton.WheelUp, false, false, 0, 0, TerminalModifiers.None, true));
    }
}
