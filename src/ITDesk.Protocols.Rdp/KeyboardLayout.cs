using System.Globalization;
using System.Runtime.InteropServices;

namespace ITDesk.Protocols.Rdp;

/// <summary>Tastaturlayout, das dem RDP-Server gemeldet wird; der Server übersetzt die Scancodes damit.</summary>
public static partial class KeyboardLayout
{
    /// <summary>US-Englisch als Rückfall.</summary>
    public const uint Fallback = 0x0409;

    /// <summary>Aktuelles Layout: unter Windows das aktive Eingabegebietsschema, sonst das der Kultur.</summary>
    public static uint Current()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (FromHkl((ulong)GetKeyboardLayout(0)) is { } id) return id;
            }
            catch (Exception)
            {
                // ignorieren, Kultur verwenden
            }
        }
        try
        {
            var id = CultureInfo.CurrentCulture.KeyboardLayoutId;
            return id > 0 ? (uint)id : Fallback;
        }
        catch (CultureNotFoundException)
        {
            return Fallback;
        }
    }

    /// <summary>
    /// Layout-Kennung aus einem Windows-HKL: das obere Wort ist das Layout (z. B. 0x0407 Deutsch, auch bei Sprache de-AT 0x0C07),
    /// Werte 0xFxxx sind Sonderlayouts – dann die Sprache (unteres Wort).
    /// </summary>
    public static uint? FromHkl(ulong hkl)
    {
        var language = (uint)(hkl & 0xFFFF);
        var layout = (uint)((hkl >> 16) & 0xFFFF);
        if (layout != 0 && (layout & 0xF000) != 0xF000) return layout;
        return language != 0 ? language : null;
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetKeyboardLayout(uint threadId);
}
