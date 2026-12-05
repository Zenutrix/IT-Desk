namespace ITDesk.Terminal;

/// <summary>Auswählbare Farbschemata für das Terminal.</summary>
public static class TerminalThemes
{
    public sealed record Theme(string Key, string Name, TerminalPalette Palette, bool IsLight = false);

    public static IReadOnlyList<Theme> All { get; } =
    [
        new("itdesk", "IT-Desk Dunkel", TerminalPalette.Default),
        // Wie „IT-Desk Dunkel“, aber auf reinem Schwarz; Cursor und Auswahl im IT-Desk-Blau.
        new("itdesk-black", "IT-Desk Schwarz", new TerminalPalette(
            foreground: 0xE6EDF5, background: 0x000000,
            cursor: TerminalPalette.Default.Cursor, selection: TerminalPalette.Default.Selection,
            ansi16:
            [
                0x000000, 0xE5534B, 0x57C38A, 0xE6B450, 0x4A9EEA, 0xB083F0, 0x39C5CF, 0xC5D0DC,
                0x5C6B7D, 0xFF7B72, 0x7EE2A8, 0xF5CD6B, 0x79BBFF, 0xCDA7FF, 0x6FE0E8, 0xFFFFFF,
            ])),
        new("itdesk-light", "IT-Desk Hell", new TerminalPalette(
            foreground: 0x1E2A38, background: 0xF7F9FC, cursor: 0x247BCC, selection: 0xB9D7F5,
            ansi16:
            [
                0x1E2A38, 0xC0392B, 0x1E8449, 0x9A6B00, 0x1F6FBF, 0x7D4CB0, 0x0E7C86, 0x8593A6,
                0x4E6580, 0xE04B3E, 0x27A85C, 0xB88400, 0x2F86E0, 0x9466C9, 0x16979F, 0x1E2A38,
            ]), IsLight: true),
        new("campbell", "Campbell (Windows Terminal)", new TerminalPalette(
            foreground: 0xCCCCCC, background: 0x0C0C0C, cursor: 0xFFFFFF, selection: 0x3A6EA5,
            ansi16:
            [
                0x0C0C0C, 0xC50F1F, 0x13A10E, 0xC19C00, 0x0037DA, 0x881798, 0x3A96DD, 0xCCCCCC,
                0x767676, 0xE74856, 0x16C60C, 0xF9F1A5, 0x3B78FF, 0xB4009E, 0x61D6D6, 0xF2F2F2,
            ])),
        new("solarized-dark", "Solarized Dunkel", new TerminalPalette(
            foreground: 0x839496, background: 0x002B36, cursor: 0x93A1A1, selection: 0x274642,
            ansi16:
            [
                0x073642, 0xDC322F, 0x859900, 0xB58900, 0x268BD2, 0xD33682, 0x2AA198, 0xEEE8D5,
                0x586E75, 0xCB4B16, 0x93A1A1, 0x839496, 0x657B83, 0x6C71C4, 0x93A1A1, 0xFDF6E3,
            ])),
        new("solarized-light", "Solarized Hell", new TerminalPalette(
            foreground: 0x657B83, background: 0xFDF6E3, cursor: 0x586E75, selection: 0xEEE8D5,
            ansi16:
            [
                0x073642, 0xDC322F, 0x859900, 0xB58900, 0x268BD2, 0xD33682, 0x2AA198, 0xEEE8D5,
                0x002B36, 0xCB4B16, 0x586E75, 0x657B83, 0x839496, 0x6C71C4, 0x93A1A1, 0xFDF6E3,
            ]), IsLight: true),
        new("classic", "Klassisch (Schwarz/Grün)", new TerminalPalette(
            foreground: 0x33FF66, background: 0x000000, cursor: 0x33FF66, selection: 0x1F5F2F,
            ansi16:
            [
                0x000000, 0xCD3131, 0x0DBC79, 0xE5E510, 0x2472C8, 0xBC3FBC, 0x11A8CD, 0xE5E5E5,
                0x666666, 0xF14C4C, 0x23D18B, 0xF5F543, 0x3B8EEA, 0xD670D6, 0x29B8DB, 0xFFFFFF,
            ])),
        new("one-half-dark", "One Half Dunkel", new TerminalPalette(
            foreground: 0xDCDFE4, background: 0x282C34, cursor: 0xDCDFE4, selection: 0x3E4451,
            ansi16:
            [
                0x282C34, 0xE06C75, 0x98C379, 0xE5C07B, 0x61AFEF, 0xC678DD, 0x56B6C2, 0xDCDFE4,
                0x5A6374, 0xE06C75, 0x98C379, 0xE5C07B, 0x61AFEF, 0xC678DD, 0x56B6C2, 0xDCDFE4,
            ])),
        new("one-half-light", "One Half Hell", new TerminalPalette(
            foreground: 0x383A42, background: 0xFAFAFA, cursor: 0x4F525D, selection: 0xD0D7E4,
            ansi16:
            [
                0x383A42, 0xE45649, 0x50A14F, 0xC18301, 0x0184BC, 0xA626A4, 0x0997B3, 0xFAFAFA,
                0x4F525D, 0xDF6C75, 0x98C379, 0xE4C07A, 0x61AFEF, 0xC577DD, 0x56B5C1, 0xFFFFFF,
            ]), IsLight: true),
        new("gruvbox-dark", "Gruvbox Dunkel", new TerminalPalette(
            foreground: 0xEBDBB2, background: 0x282828, cursor: 0xEBDBB2, selection: 0x504945,
            ansi16:
            [
                0x282828, 0xCC241D, 0x98971A, 0xD79921, 0x458588, 0xB16286, 0x689D6A, 0xA89984,
                0x928374, 0xFB4934, 0xB8BB26, 0xFABD2F, 0x83A598, 0xD3869B, 0x8EC07C, 0xEBDBB2,
            ])),
        new("nord", "Nord", new TerminalPalette(
            foreground: 0xD8DEE9, background: 0x2E3440, cursor: 0xD8DEE9, selection: 0x434C5E,
            ansi16:
            [
                0x3B4252, 0xBF616A, 0xA3BE8C, 0xEBCB8B, 0x81A1C1, 0xB48EAD, 0x88C0D0, 0xE5E9F0,
                0x4C566A, 0xBF616A, 0xA3BE8C, 0xEBCB8B, 0x81A1C1, 0xB48EAD, 0x8FBCBB, 0xECEFF4,
            ])),
        new("tango-dark", "Tango Dunkel", new TerminalPalette(
            foreground: 0xD3D7CF, background: 0x000000, cursor: 0xFFFFFF, selection: 0x3465A4,
            ansi16:
            [
                0x000000, 0xCC0000, 0x4E9A06, 0xC4A000, 0x3465A4, 0x75507B, 0x06989A, 0xD3D7CF,
                0x555753, 0xEF2929, 0x8AE234, 0xFCE94F, 0x729FCF, 0xAD7FA8, 0x34E2E2, 0xEEEEEC,
            ])),
        new("tango-light", "Tango Hell", new TerminalPalette(
            foreground: 0x555753, background: 0xFFFFFF, cursor: 0x000000, selection: 0xB5D0F0,
            ansi16:
            [
                0x000000, 0xCC0000, 0x4E9A06, 0xC4A000, 0x3465A4, 0x75507B, 0x06989A, 0xD3D7CF,
                0x555753, 0xEF2929, 0x8AE234, 0xFCE94F, 0x729FCF, 0xAD7FA8, 0x34E2E2, 0xEEEEEC,
            ]), IsLight: true),
    ];


    public static Theme Find(string? key) => All.FirstOrDefault(t => t.Key == key) ?? All[0];
}

/// <summary>Reaktion auf das Glockenzeichen (BEL).</summary>
public enum TerminalBellMode { Off, Visual, Sound, Both }
