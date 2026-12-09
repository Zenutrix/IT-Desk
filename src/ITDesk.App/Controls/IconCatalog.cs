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
    // Nach Themen sortiert, damit Verwandtes in der Auswahl nebeneinander steht.
    // Schlüssel werden gespeichert: nie umbenennen, nur ergänzen.
    public static IReadOnlyList<IconChoice> Icons { get; } =
    [
        // Organisation und Orte
        new("folder", "Ordner", Controls.Icons.Folder),
        new("building", "Firma", Controls.Icons.Building),
        new("campus", "Standorte", Controls.Icons.BuildingMultiple),
        new("home", "Standort", Controls.Icons.Domain),
        new("factory", "Fabrik", Controls.Icons.BuildingFactory),
        new("shop", "Laden", Controls.Icons.BuildingShop),
        new("bank", "Bank", Controls.Icons.BuildingBank),
        new("government", "Behörde", Controls.Icons.BuildingGovernment),
        new("school", "Schule", Controls.Icons.HatGraduation),
        new("hotel", "Hotel", Controls.Icons.Bed),
        new("food", "Restaurant", Controls.Icons.Food),
        new("coffee", "Café", Controls.Icons.Coffee),
        new("pin", "Ort", Controls.Icons.MapPin),
        new("map", "Karte", Controls.Icons.Map),
        new("earth", "Welt", Controls.Icons.Earth),
        new("car", "Auto", Controls.Icons.VehicleCar),
        new("truck", "Lager / Logistik", Controls.Icons.VehicleTruck),
        new("airplane", "Flughafen", Controls.Icons.Airplane),
        new("mountain", "Berg", Controls.Icons.Mountain),
        new("tent", "Camping", Controls.Icons.Tent),
        new("tree", "Natur", Controls.Icons.TreeDeciduous),
        new("sun", "Sonne", Controls.Icons.WeatherSunny),
        new("users", "Team", Controls.Icons.Users),
        new("department", "Abteilung", Controls.Icons.PeopleTeam),
        new("support", "Support", Controls.Icons.PersonSupport),
        new("briefcase", "Projekt", Controls.Icons.Briefcase),

        // Geräte
        new("desktop", "Arbeitsplatz", Controls.Icons.Desktop),
        new("tower", "PC / Tower", Controls.Icons.DesktopTower),
        new("imac", "All-in-One", Controls.Icons.DesktopMac),
        new("laptop", "Notebook", Controls.Icons.Laptop),
        new("tablet", "Tablet", Controls.Icons.Tablet),
        new("phone", "Telefon", Controls.Icons.Phone),
        new("devices", "Geräte", Controls.Icons.PhoneLaptop),
        new("keyboard", "Tastatur", Controls.Icons.Keyboard),
        new("tv", "Fernseher / Display", Controls.Icons.Tv),
        new("projector", "Beamer", Controls.Icons.ProjectionScreen),
        new("meetingroom", "Besprechungsraum", Controls.Icons.DeviceMeetingRoom),
        new("printer", "Drucker", Controls.Icons.Printer),
        new("scanner", "Scanner", Controls.Icons.Scan),
        new("camera", "Kamera", Controls.Icons.Camera),
        new("photo", "Fotokamera", Controls.Icons.CameraPhoto),
        new("headset", "Headset", Controls.Icons.Headset),
        new("speaker", "Lautsprecher", Controls.Icons.Speaker),
        new("mic", "Mikrofon", Controls.Icons.Mic),
        new("usb", "USB-Stick", Controls.Icons.UsbStick),
        new("ups", "USV / Akku", Controls.Icons.Battery),
        new("light", "Licht", Controls.Icons.Lightbulb),
        new("temperature", "Temperatur", Controls.Icons.Temperature),
        new("gauge", "Messgerät", Controls.Icons.Gauge),

        // Netzwerk
        new("server", "Server", Controls.Icons.Host),
        new("servers", "Serverschrank", Controls.Icons.ServerMultiple),
        new("switch", "Switch", Controls.Icons.Switch),
        new("router", "Router", Controls.Icons.Router),
        new("wifi", "WLAN", Controls.Icons.Wifi),
        new("network", "Netzwerk", Controls.Icons.NetworkCheck),
        new("plug", "Anschluss", Controls.Icons.PlugConnected),
        new("cellular", "Mobilfunk", Controls.Icons.Cellular),
        new("globe", "Web", Controls.Icons.Web),
        new("webapp", "Webanwendung", Controls.Icons.GlobeDesktop),
        new("monitoring", "Überwachung", Controls.Icons.Pulse),

        // Server, Daten und Cloud
        new("database", "Datenbank", Controls.Icons.Database),
        new("storage", "Speicher / NAS", Controls.Icons.Storage),
        new("vm", "Virtualisierung", Controls.Icons.Layers),
        new("cloud", "Cloud", Controls.Icons.Cloud),
        new("clouddb", "Cloud-Datenbank", Controls.Icons.CloudDatabase),
        new("backup", "Backup", Controls.Icons.CloudArchive),
        new("sync", "Synchronisation", Controls.Icons.CloudSync),
        new("archive", "Archiv", Controls.Icons.Archive),
        new("window", "Anwendung", Controls.Icons.Window),
        new("apps", "Apps", Controls.Icons.Apps),
        new("grid", "Raster", Controls.Icons.Grid),
        new("chart", "Statistik", Controls.Icons.DataBar),
        new("report", "Bericht", Controls.Icons.DataPie),
        new("trend", "Trend", Controls.Icons.DataTrending),
        new("bot", "Bot / Automatisierung", Controls.Icons.Bot),
        new("ai", "KI", Controls.Icons.BrainCircuit),

        // Fernwartung
        new("terminal", "Terminal", Controls.Icons.Terminal),
        new("vnc", "VNC", Controls.Icons.Vnc),
        new("teamviewer", "TeamViewer", Controls.Icons.TeamViewer),
        new("anydesk", "AnyDesk", Controls.Icons.AnyDesk),
        new("remote", "Fernwartung", Controls.Icons.RemoteSupport),

        // Sicherheit
        new("firewall", "Firewall", Controls.Icons.Firewall),
        new("shield", "Sicherheit", Controls.Icons.Shield),
        new("vpn", "VPN", Controls.Icons.ShieldLock),
        new("alarm", "Alarm", Controls.Icons.ShieldError),
        new("lock", "Geschützt", Controls.Icons.Lock),
        new("unlocked", "Offen", Controls.Icons.LockOpen),
        new("keys", "Schlüssel", Controls.Icons.KeyMultiple),
        new("password", "Passwort", Controls.Icons.Password),
        new("fingerprint", "Fingerabdruck", Controls.Icons.Fingerprint),
        new("certificate", "Zertifikat", Controls.Icons.Certificate),
        new("warning", "Warnung", Controls.Icons.Warning),
        new("bug", "Fehler / Bug", Controls.Icons.Bug),

        // Büro und Kommunikation
        new("mail", "E-Mail", Controls.Icons.Mail),
        new("call", "Telefonie", Controls.Icons.Call),
        new("chat", "Chat", Controls.Icons.Chat),
        new("calendar", "Kalender", Controls.Icons.Calendar),
        new("clock", "Zeit", Controls.Icons.Clock),
        new("document", "Dokument", Controls.Icons.Document),
        new("notebook", "Notizbuch", Controls.Icons.Notebook),
        new("book", "Handbuch", Controls.Icons.Book),
        new("ticket", "Ticket", Controls.Icons.Ticket),
        new("megaphone", "Ankündigung", Controls.Icons.Megaphone),
        new("money", "Finanzen", Controls.Icons.Money),
        new("receipt", "Kasse", Controls.Icons.Receipt),
        new("cart", "Shop / Einkauf", Controls.Icons.Cart),
        new("calculator", "Rechner", Controls.Icons.Calculator),

        // Entwicklung
        new("code", "Entwicklung", Controls.Icons.Code),
        new("git", "Git", Controls.Icons.BranchFork),
        new("lab", "Test / Labor", Controls.Icons.Beaker),
        new("rocket", "Produktion", Controls.Icons.Rocket),
        new("plugin", "Erweiterung", Controls.Icons.PuzzlePiece),
        new("flow", "Ablauf", Controls.Icons.Flow),
        new("wrench", "Werkzeug", Controls.Icons.Wrench),
        new("toolbox", "Werkzeugkasten", Controls.Icons.Toolbox),

        // Sonstiges
        new("tag", "Markierung", Controls.Icons.Tag),
        new("star", "Stern", Controls.Icons.Star),
        new("heart", "Herz", Controls.Icons.Heart),
        new("flag", "Flagge", Controls.Icons.Flag),
        new("bookmark", "Lesezeichen", Controls.Icons.Bookmark),
        new("pinned", "Angeheftet", Controls.Icons.Pin),
        new("trophy", "Pokal", Controls.Icons.Trophy),
        new("leaf", "Blatt", Controls.Icons.Leaf),
        new("fire", "Feuer", Controls.Icons.Fire),
        new("gift", "Geschenk", Controls.Icons.Gift),
        new("paint", "Design", Controls.Icons.PaintBrush),
        new("music", "Musik", Controls.Icons.MusicNote),
        new("games", "Spiele", Controls.Icons.Games),
        new("emoji", "Smiley", Controls.Icons.Emoji),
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

    /// <summary>„Standard“ der Sitzungen. Das Farbfeld zeigt Grau; das Symbol selbst folgt der Textfarbe (siehe <see cref="BrushFor(Entry)"/>).</summary>
    public static ColorChoice EntryDefault { get; } = Make(null, "Standard", Controls.Palette.Slate);

    public static ColorChoice FolderDefault { get; } = Make(null, "Standard", ((ISolidColorBrush)Controls.Icons.FolderBrush).Color);

    /// <summary>Wirksame Farbe einer Sitzung bzw. eines Ordners.</summary>
    public static ColorChoice ColorFor(Entry e) => FindColor(e.Color) ?? EntryDefault;

    /// <summary>Symbolfarbe einer Sitzung: die eigene Farbe, sonst null (= Textfarbe des Themas).</summary>
    public static IBrush? BrushFor(Entry e) => FindColor(e.Color)?.Brush;
    public static ColorChoice ColorFor(Folder f) => FindColor(f.Color) ?? FolderDefault;
}
