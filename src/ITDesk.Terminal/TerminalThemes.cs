namespace ITDesk.Terminal;

/// <summary>Auswählbare Farbschemata für das Terminal.</summary>
public static class TerminalThemes
{
    public sealed record Theme(string Key, string Name, TerminalPalette Palette, bool IsLight = false);

    public static IReadOnlyList<Theme> All { get; } =
    [
        new("itdesk", "IT-Desk Dunkel", TerminalPalette.Default),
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
    ];

    public static Theme Find(string? key) => All.FirstOrDefault(t => t.Key == key) ?? All[0];
}
