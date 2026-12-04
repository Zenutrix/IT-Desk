using Avalonia.Input;
using ITDesk.Protocols.Rdp;

namespace ITDesk.App.Controls;

/// <summary>
/// Physische Taste (Position auf der Tastatur, unabhängig vom Layout) → Set-1-Scancode für RDP.
/// Der Server übersetzt die Scancodes mit seinem Tastaturlayout – so funktionieren auch Umlaute, AltGr und Tottasten.
/// </summary>
public static class RdpKeyMap
{
    private static readonly Dictionary<PhysicalKey, RdpScancode> Map = new()
    {
        // Hauptblock
        [PhysicalKey.Escape] = new(0x01),
        [PhysicalKey.Digit1] = new(0x02), [PhysicalKey.Digit2] = new(0x03), [PhysicalKey.Digit3] = new(0x04),
        [PhysicalKey.Digit4] = new(0x05), [PhysicalKey.Digit5] = new(0x06), [PhysicalKey.Digit6] = new(0x07),
        [PhysicalKey.Digit7] = new(0x08), [PhysicalKey.Digit8] = new(0x09), [PhysicalKey.Digit9] = new(0x0A),
        [PhysicalKey.Digit0] = new(0x0B),
        [PhysicalKey.Minus] = new(0x0C), [PhysicalKey.Equal] = new(0x0D), [PhysicalKey.Backspace] = new(0x0E),
        [PhysicalKey.Tab] = new(0x0F),
        [PhysicalKey.Q] = new(0x10), [PhysicalKey.W] = new(0x11), [PhysicalKey.E] = new(0x12), [PhysicalKey.R] = new(0x13),
        [PhysicalKey.T] = new(0x14), [PhysicalKey.Y] = new(0x15), [PhysicalKey.U] = new(0x16), [PhysicalKey.I] = new(0x17),
        [PhysicalKey.O] = new(0x18), [PhysicalKey.P] = new(0x19),
        [PhysicalKey.BracketLeft] = new(0x1A), [PhysicalKey.BracketRight] = new(0x1B), [PhysicalKey.Enter] = new(0x1C),
        [PhysicalKey.ControlLeft] = new(0x1D),
        [PhysicalKey.A] = new(0x1E), [PhysicalKey.S] = new(0x1F), [PhysicalKey.D] = new(0x20), [PhysicalKey.F] = new(0x21),
        [PhysicalKey.G] = new(0x22), [PhysicalKey.H] = new(0x23), [PhysicalKey.J] = new(0x24), [PhysicalKey.K] = new(0x25),
        [PhysicalKey.L] = new(0x26),
        [PhysicalKey.Semicolon] = new(0x27), [PhysicalKey.Quote] = new(0x28), [PhysicalKey.Backquote] = new(0x29),
        [PhysicalKey.ShiftLeft] = new(0x2A), [PhysicalKey.Backslash] = new(0x2B),
        [PhysicalKey.Z] = new(0x2C), [PhysicalKey.X] = new(0x2D), [PhysicalKey.C] = new(0x2E), [PhysicalKey.V] = new(0x2F),
        [PhysicalKey.B] = new(0x30), [PhysicalKey.N] = new(0x31), [PhysicalKey.M] = new(0x32),
        [PhysicalKey.Comma] = new(0x33), [PhysicalKey.Period] = new(0x34), [PhysicalKey.Slash] = new(0x35),
        [PhysicalKey.ShiftRight] = new(0x36),
        [PhysicalKey.AltLeft] = new(0x38), [PhysicalKey.Space] = new(0x39), [PhysicalKey.CapsLock] = new(0x3A),
        [PhysicalKey.IntlBackslash] = new(0x56),   // <>|-Taste der deutschen Tastatur
        [PhysicalKey.IntlRo] = new(0x73), [PhysicalKey.IntlYen] = new(0x7D),
        [PhysicalKey.Convert] = new(0x79), [PhysicalKey.NonConvert] = new(0x7B), [PhysicalKey.KanaMode] = new(0x70),

        // Funktionstasten
        [PhysicalKey.F1] = new(0x3B), [PhysicalKey.F2] = new(0x3C), [PhysicalKey.F3] = new(0x3D), [PhysicalKey.F4] = new(0x3E),
        [PhysicalKey.F5] = new(0x3F), [PhysicalKey.F6] = new(0x40), [PhysicalKey.F7] = new(0x41), [PhysicalKey.F8] = new(0x42),
        [PhysicalKey.F9] = new(0x43), [PhysicalKey.F10] = new(0x44), [PhysicalKey.F11] = new(0x57), [PhysicalKey.F12] = new(0x58),
        [PhysicalKey.F13] = new(0x64), [PhysicalKey.F14] = new(0x65), [PhysicalKey.F15] = new(0x66), [PhysicalKey.F16] = new(0x67),
        [PhysicalKey.F17] = new(0x68), [PhysicalKey.F18] = new(0x69), [PhysicalKey.F19] = new(0x6A), [PhysicalKey.F20] = new(0x6B),
        [PhysicalKey.F21] = new(0x6C), [PhysicalKey.F22] = new(0x6D), [PhysicalKey.F23] = new(0x6E), [PhysicalKey.F24] = new(0x76),

        // Rechte Modifikatoren und Windows-Tasten (erweitert)
        [PhysicalKey.ControlRight] = new(0x1D, true), [PhysicalKey.AltRight] = new(0x38, true),
        [PhysicalKey.MetaLeft] = new(0x5B, true), [PhysicalKey.MetaRight] = new(0x5C, true), [PhysicalKey.ContextMenu] = new(0x5D, true),

        // Navigationsblock (erweitert)
        [PhysicalKey.PrintScreen] = new(0x37, true), [PhysicalKey.ScrollLock] = new(0x46),
        [PhysicalKey.Insert] = new(0x52, true), [PhysicalKey.Delete] = new(0x53, true),
        [PhysicalKey.Home] = new(0x47, true), [PhysicalKey.End] = new(0x4F, true),
        [PhysicalKey.PageUp] = new(0x49, true), [PhysicalKey.PageDown] = new(0x51, true),
        [PhysicalKey.ArrowUp] = new(0x48, true), [PhysicalKey.ArrowLeft] = new(0x4B, true),
        [PhysicalKey.ArrowDown] = new(0x50, true), [PhysicalKey.ArrowRight] = new(0x4D, true),

        // Ziffernblock
        [PhysicalKey.NumLock] = new(0x45),
        [PhysicalKey.NumPadDivide] = new(0x35, true), [PhysicalKey.NumPadMultiply] = new(0x37),
        [PhysicalKey.NumPadSubtract] = new(0x4A), [PhysicalKey.NumPadAdd] = new(0x4E), [PhysicalKey.NumPadEnter] = new(0x1C, true),
        [PhysicalKey.NumPad7] = new(0x47), [PhysicalKey.NumPad8] = new(0x48), [PhysicalKey.NumPad9] = new(0x49),
        [PhysicalKey.NumPad4] = new(0x4B), [PhysicalKey.NumPad5] = new(0x4C), [PhysicalKey.NumPad6] = new(0x4D),
        [PhysicalKey.NumPad1] = new(0x4F), [PhysicalKey.NumPad2] = new(0x50), [PhysicalKey.NumPad3] = new(0x51),
        [PhysicalKey.NumPad0] = new(0x52), [PhysicalKey.NumPadDecimal] = new(0x53),
        [PhysicalKey.NumPadEqual] = new(0x59), [PhysicalKey.NumPadComma] = new(0x7E),

        // Multimedia- und Browsertasten (erweitert)
        [PhysicalKey.MediaTrackPrevious] = new(0x10, true), [PhysicalKey.MediaTrackNext] = new(0x19, true),
        [PhysicalKey.AudioVolumeMute] = new(0x20, true), [PhysicalKey.LaunchApp2] = new(0x21, true),
        [PhysicalKey.MediaPlayPause] = new(0x22, true), [PhysicalKey.MediaStop] = new(0x24, true),
        [PhysicalKey.AudioVolumeDown] = new(0x2E, true), [PhysicalKey.AudioVolumeUp] = new(0x30, true),
        [PhysicalKey.BrowserHome] = new(0x32, true),
        [PhysicalKey.Power] = new(0x5E, true), [PhysicalKey.Sleep] = new(0x5F, true), [PhysicalKey.WakeUp] = new(0x63, true),
        [PhysicalKey.BrowserSearch] = new(0x65, true), [PhysicalKey.BrowserFavorites] = new(0x66, true),
        [PhysicalKey.BrowserRefresh] = new(0x67, true), [PhysicalKey.BrowserStop] = new(0x68, true),
        [PhysicalKey.BrowserForward] = new(0x69, true), [PhysicalKey.BrowserBack] = new(0x6A, true),
        [PhysicalKey.LaunchApp1] = new(0x6B, true), [PhysicalKey.LaunchMail] = new(0x6C, true), [PhysicalKey.MediaSelect] = new(0x6D, true),
    };

    /// <summary>Alle bekannten Zuordnungen (für Tests).</summary>
    public static IReadOnlyDictionary<PhysicalKey, RdpScancode> All => Map;

    public static bool TryGetScancode(PhysicalKey key, out RdpScancode scancode) => Map.TryGetValue(key, out scancode);

    /// <summary>
    /// Kürzel, die IT-Desk selbst behält und nicht an den Server gehen: Strg+Tab / Strg+Umschalt+Tab (Tabwechsel).
    /// </summary>
    public static bool IsAppShortcut(PhysicalKey key, KeyModifiers modifiers) =>
        key == PhysicalKey.Tab && (modifiers & KeyModifiers.Control) != 0 && (modifiers & (KeyModifiers.Alt | KeyModifiers.Meta)) == 0;

    /// <summary>Strg+Alt+Ende sendet wie bei mstsc Strg+Alt+Entf an den Server.</summary>
    public static bool IsCtrlAltDelShortcut(PhysicalKey key, KeyModifiers modifiers) =>
        key == PhysicalKey.End && (modifiers & (KeyModifiers.Control | KeyModifiers.Alt)) == (KeyModifiers.Control | KeyModifiers.Alt);
}
