using Avalonia.Media;

namespace ITDesk.App.Controls;

/// <summary>
/// Zentrale Farbpalette. Alle Akzentfarben sind gedämpft und auf das Markenblau (#247BCC)
/// abgestimmt: ähnliche Sättigung und Helligkeit, damit nichts „knallt“ – auf hellem und dunklem Hintergrund lesbar.
/// </summary>
public static class Palette
{
    // Grundtöne (auch für die frei wählbaren Farben)
    public static readonly Color Blue = Color.Parse("#4A8BD0");
    public static readonly Color Teal = Color.Parse("#3B9AAA");
    public static readonly Color Green = Color.Parse("#3E9E7E");
    public static readonly Color Amber = Color.Parse("#C99A45");
    public static readonly Color Orange = Color.Parse("#CC8146");
    public static readonly Color Red = Color.Parse("#C95A52");
    public static readonly Color Rose = Color.Parse("#B96A8A");
    public static readonly Color Violet = Color.Parse("#8279C4");
    public static readonly Color Slate = Color.Parse("#8593A6");

    // Bedeutungen
    public static readonly Color Rdp = Blue;
    public static readonly Color Ssh = Green;
    public static readonly Color Web = Violet;
    public static readonly Color Folder = Amber;
    public static readonly Color Favorite = Color.Parse("#D6A93B");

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
