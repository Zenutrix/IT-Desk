using Avalonia.Media;
using ITDesk.Core;

namespace ITDesk.App.Controls;

/// <summary>Wählbares Symbol. <see cref="Key"/> null = Standardsymbol (Ordner bzw. Sitzungstyp).</summary>
public sealed record IconChoice(string? Key, string Label, Geometry Geometry)
{
    public bool IsDefault => Key is null;
}

/// <summary>Wählbare Farbe. <see cref="Key"/> null = Standardfarbe.</summary>
public sealed record ColorChoice(string? Key, string Label, IBrush Brush, IBrush Tint)
{
    public bool IsDefault => Key is null;
}

/// <summary>
/// Symbole und Farben, die für Ordner und Sitzungen gewählt werden können.
/// Gespeichert wird nur der Schlüssel – unbekannte Schlüssel (z. B. aus neueren Versionen) fallen auf den Standard zurück.
/// </summary>
public static class IconCatalog
{
    public static IReadOnlyList<IconChoice> Icons { get; } =
    [
        new("folder", "Ordner", Controls.Icons.Folder),
        new("building", "Firma", Controls.Icons.Building),
        new("home", "Standort", Controls.Icons.Domain),
        new("pin", "Ort", Controls.Icons.MapPin),
        new("users", "Team", Controls.Icons.Users),
        new("briefcase", "Projekt", Controls.Icons.Briefcase),
        new("server", "Server", Controls.Icons.Host),
        new("desktop", "Arbeitsplatz", Controls.Icons.Desktop),
        new("laptop", "Notebook", Controls.Icons.Laptop),
        new("terminal", "Terminal", Controls.Icons.Terminal),
        new("globe", "Web", Controls.Icons.Web),
        new("vnc", "VNC", Controls.Icons.Vnc),
        new("teamviewer", "TeamViewer", Controls.Icons.TeamViewer),
        new("anydesk", "AnyDesk", Controls.Icons.AnyDesk),
        new("remote", "Fernwartung", Controls.Icons.RemoteSupport),
        new("database", "Datenbank", Controls.Icons.Database),
        new("storage", "Speicher / NAS", Controls.Icons.Storage),
        new("vm", "Virtualisierung", Controls.Icons.Layers),
        new("cloud", "Cloud", Controls.Icons.Cloud),
        new("firewall", "Firewall", Controls.Icons.Firewall),
        new("shield", "Sicherheit", Controls.Icons.Shield),
        new("switch", "Switch", Controls.Icons.Switch),
        new("router", "Router", Controls.Icons.Router),
        new("wifi", "WLAN", Controls.Icons.Wifi),
        new("printer", "Drucker", Controls.Icons.Printer),
        new("camera", "Kamera", Controls.Icons.Camera),
        new("phone", "Telefon", Controls.Icons.Phone),
        new("mail", "E-Mail", Controls.Icons.Mail),
        new("code", "Entwicklung", Controls.Icons.Code),
        new("hotel", "Hotel", Controls.Icons.Bed),
        new("mountain", "Berg", Controls.Icons.Mountain),
        new("tent", "Camping", Controls.Icons.Tent),
        new("tag", "Markierung", Controls.Icons.Tag),
        new("star", "Stern", Controls.Icons.Star),
        new("lock", "Geschützt", Controls.Icons.Lock),
    ];

    private static readonly Dictionary<string, IconChoice> ByKey = Icons.ToDictionary(i => i.Key!);

    public static Geometry? FindIcon(string? key) => key is not null && ByKey.TryGetValue(key, out var c) ? c.Geometry : null;

    /// <summary>Auswahlliste: Standardsymbol immer zuerst.</summary>
    public static IReadOnlyList<IconChoice> ChoicesWithDefault(Geometry standard, string label) =>
        [new IconChoice(null, label, standard), .. Icons];

    // ---- Farben ----

    // Schlüssel bleiben stabil (werden gespeichert), nur die Farbtöne kommen aus der zentralen Palette.
    private static readonly (string Key, string Label, Color Color)[] Choices =
    [
        ("blue", "Blau", Controls.Palette.Blue),
        ("teal", "Petrol", Controls.Palette.Teal),
        ("green", "Grün", Controls.Palette.Green),
        ("amber", "Ocker", Controls.Palette.Amber),
        ("orange", "Orange", Controls.Palette.Orange),
        ("red", "Rot", Controls.Palette.Red),
        ("pink", "Altrosa", Controls.Palette.Rose),
        ("violet", "Violett", Controls.Palette.Violet),
        ("slate", "Grau", Controls.Palette.Slate),
    ];

    public static IReadOnlyList<ColorChoice> Colors { get; } =
        [.. Choices.Select(p => Make(p.Key, p.Label, p.Color))];

    private static readonly Dictionary<string, ColorChoice> ColorByKey = Colors.ToDictionary(c => c.Key!);

    public static ColorChoice? FindColor(string? key) => key is not null && ColorByKey.TryGetValue(key, out var c) ? c : null;

    /// <summary>Auswahlliste: Standardfarbe immer zuerst.</summary>
    public static IReadOnlyList<ColorChoice> ColorsWithDefault(ColorChoice standard) => [standard, .. Colors];

    public static ColorChoice Make(string? key, string label, Color color) =>
        new(key, label, Controls.Palette.Brush(color), Controls.Palette.Tint(color));

    private static readonly Dictionary<ConnectionType, ColorChoice> TypeDefaults = Enum.GetValues<ConnectionType>()
        .ToDictionary(t => t, t => Make(null, "Standard", ((ISolidColorBrush)Controls.Icons.BrushForType(t)).Color));

    public static ColorChoice FolderDefault { get; } = Make(null, "Standard", ((ISolidColorBrush)Controls.Icons.FolderBrush).Color);

    public static ColorChoice DefaultFor(ConnectionType t) =>
        TypeDefaults.TryGetValue(t, out var c) ? c : Make(null, "Standard", ((ISolidColorBrush)Controls.Icons.BrushForType(t)).Color);

    /// <summary>Wirksame Farbe einer Sitzung bzw. eines Ordners.</summary>
    public static ColorChoice ColorFor(Entry e) => FindColor(e.Color) ?? DefaultFor(e.Type);
    public static ColorChoice ColorFor(Folder f) => FindColor(f.Color) ?? FolderDefault;
}
