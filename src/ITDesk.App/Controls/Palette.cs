using Avalonia.Media;

namespace ITDesk.App.Controls;

/// <summary>
/// Zentrale Farbpalette. Alle Akzentfarben sind gedämpft und auf das Markenblau (#247BCC)
/// abgestimmt: gleiche wahrgenommene Helligkeit und Sättigung (OKLCH L 0,67 / C 0,12, nur der Farbton wechselt),
/// damit nichts „knallt“ oder absäuft – auf hellem und dunklem Hintergrund lesbar.
/// </summary>
public static class Palette
{
    // Grundtöne (auch für die frei wählbaren Farben)
    public static readonly Color Blue = Color.Parse("#579ADC");
    public static readonly Color Teal = Color.Parse("#2FA6B3");
    public static readonly Color Green = Color.Parse("#45AC7B");
    public static readonly Color Amber = Color.Parse("#BC8C30");
    public static readonly Color Orange = Color.Parse("#CD8047");
    public static readonly Color Red = Color.Parse("#D5766F");
    public static readonly Color Rose = Color.Parse("#CE7499");
    public static readonly Color Violet = Color.Parse("#9588DA");
    public static readonly Color Slate = Color.Parse("#8897A7");

    // Bedeutungen. Ordner: derselbe Gelbton wie Ocker, nur heller, damit sie im Baum als Gliederung auffallen.
    public static readonly Color Folder = Color.Parse("#EBB34B");
    public static readonly Color Favorite = Folder;

    public static readonly IBrush Success = Brush(Green);
    public static readonly IBrush Warning = Brush(Orange);
    public static readonly IBrush Pending = Brush(Amber);
    public static readonly IBrush Error = Brush(Red);
    public static readonly IBrush Neutral = Brush(Slate);
    public static readonly IBrush Info = Brush(Blue);

    public static IBrush Brush(Color c) => new SolidColorBrush(c);

    /// <summary>Zarte Hinterlegung derselben Farbe (für Symbolkacheln und Ordnerfüllung).</summary>
    public static IBrush Tint(Color c) => new SolidColorBrush(Color.FromArgb(0x26, c.R, c.G, c.B));
}
