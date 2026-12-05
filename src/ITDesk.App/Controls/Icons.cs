using Avalonia.Media;
using ITDesk.Core;

namespace ITDesk.App.Controls;

/// <summary>
/// Eigene Linien-Icons im 24×24-Raster, passend zum kantigen IT-Desk-Signet.
/// Werden mit <see cref="IconPath"/> gezeichnet (Strichstärke unabhängig von der Größe).
/// </summary>
public static class Icons
{
    public static readonly Geometry Folder = P("M3,6.5 H9.5 L11.5,9 H21 V19 H3 Z");
    public static readonly Geometry FolderPlus = P("M3,6.5 H9.5 L11.5,9 H21 V19 H3 Z M12,11.5 V16.5 M9.5,14 H14.5");
    // RDP und SSH erscheinen als gefüllte Kachel mit hellem Bildsymbol (siehe BadgeGlyph); die Geometrie ist nur der Umriss für Ausnahmefälle.
    public static readonly Geometry Rdp = P("M4,4.5 H20 A3,3 0 0 1 23,7.5 V16.5 A3,3 0 0 1 20,19.5 H4 A3,3 0 0 1 1,16.5 V7.5 A3,3 0 0 1 4,4.5 Z");
    public static readonly Geometry Ssh = P("M4,4.5 H20 A3,3 0 0 1 23,7.5 V16.5 A3,3 0 0 1 20,19.5 H4 A3,3 0 0 1 1,16.5 V7.5 A3,3 0 0 1 4,4.5 Z");

    /// <summary>Bildschirm (frühere RDP-Linienform) – für Symbolauswahl und Kategorien.</summary>
    public static readonly Geometry Desktop = P("M3,4.5 H21 V16 H3 Z M8.5,20 H15.5 M12,16 V20");
    /// <summary>Terminalfenster (frühere SSH-Linienform) – für Symbolauswahl und Kategorien.</summary>
    public static readonly Geometry Terminal = P("M3,4.5 H21 V19.5 H3 Z M7,9.5 L10,12 L7,14.5 M12,15 H16.5");

    /// <summary>Kräftige Innenformen für die Kacheln: Bildschirm (RDP) und Eingabeaufforderung (SSH).</summary>
    private static readonly Geometry RdpGlyph = P("M5.5,6.5 H18.5 V14.5 H5.5 Z M9.5,18 H14.5 M12,14.5 V18");
    private static readonly Geometry SshGlyph = P("M6.5,8 L10.5,12 L6.5,16 M12.5,16.5 H17.5");

    /// <summary>Innenform, wenn die Geometrie als gefüllte Kachel gezeichnet wird (RDP, SSH); sonst null.
    /// Früher stand dort „RDP“/„SSH“ als Text – bei 15 px nicht lesbar.</summary>
    public static Geometry? BadgeGlyph(Geometry? g) =>
        ReferenceEquals(g, Rdp) ? RdpGlyph : ReferenceEquals(g, Ssh) ? SshGlyph : null;
    public static readonly Geometry Web = P("M12,3 A9,9 0 1 1 11.99,3 Z M3,12 H21 M12,3 C8.5,6.5 8.5,17.5 12,21 M12,3 C15.5,6.5 15.5,17.5 12,21");
    // Eigene Symbole statt Herstellerlogos (Markenrecht); unterscheidbar über Form und Typfarbe.
    /// <summary>VNC: Bildschirm mit Auge (Bildschirm eines anderen Rechners ansehen und steuern).</summary>
    public static readonly Geometry Vnc = P("M3,4.5 H21 V16 H3 Z M8.5,20 H15.5 M12,16 V20 M6.5,10.25 C8.8,7.2 15.2,7.2 17.5,10.25 C15.2,13.3 8.8,13.3 6.5,10.25 Z M13.4,10.25 A1.4,1.4 0 1 1 13.39,10.25 Z");
    /// <summary>TeamViewer: abgerundetes Feld mit Pfeilen in beide Richtungen (Fernwartung hin und zurück).</summary>
    public static readonly Geometry TeamViewer = P("M6.5,3 H17.5 A3.5,3.5 0 0 1 21,6.5 V17.5 A3.5,3.5 0 0 1 17.5,21 H6.5 A3.5,3.5 0 0 1 3,17.5 V6.5 A3.5,3.5 0 0 1 6.5,3 Z M7,9.5 H16.5 M14,7 L16.5,9.5 L14,12 M17,14.5 H7.5 M10,12 L7.5,14.5 L10,17");
    /// <summary>AnyDesk: Bildschirm mit Blitz (schnelle Fernwartung).</summary>
    public static readonly Geometry AnyDesk = P("M3,4.5 H21 V16 H3 Z M8.5,20 H15.5 M12,16 V20 M13.2,6.5 L9.8,10.8 H12.3 L11,14.3 L14.4,9.7 H11.9 Z");
    /// <summary>Allgemeine Fernwartung: zwei Bildschirme mit Pfeilen.</summary>
    public static readonly Geometry RemoteSupport = P("M2.5,5 H11 V11.5 H2.5 Z M13,12.5 H21.5 V19 H13 Z M5,15 V17.5 H9.5 M8,16 L9.5,17.5 L8,19 M19,9 V6.5 H14.5 M16,5 L14.5,6.5 L16,8");
    /// <summary>Einmalcode (Stoppuhr).</summary>
    public static readonly Geometry Otp = P("M12,7.5 A6.75,6.75 0 1 1 11.99,7.5 Z M12,11 V14.5 L14.3,15.8 M9.5,3 H14.5 M12,3 V7.5 M18.2,6.3 L19.6,7.7");
    public static readonly Geometry Play = P("M8,5 L19,12 L8,19 Z");
    /// <summary>Extern öffnen: Rahmen mit Pfeil nach außen.</summary>
    public static readonly Geometry External = P("M14,4 H20 V10 M20,4 L11,13 M18,14 V20 H4 V6 H10");
    /// <summary>Verschieben: Ordner mit Pfeil.</summary>
    /// <summary>Geteilte Ansicht: Fenster mit rechter Hälfte.</summary>
    public static readonly Geometry SplitRight = P("M3,5 H21 V19 H3 Z M13,5 V19 M15.5,9.5 H18.5 M15.5,12 H18.5 M15.5,14.5 H18.5");
    public static readonly Geometry Move = P("M3,6.5 H9.5 L11.5,9 H21 V19 H3 Z M8.5,14 H15.5 M13,11.5 L15.5,14 L13,16.5");
    /// <summary>Alle erweitern: Pfeile auseinander.</summary>
    public static readonly Geometry ExpandAll = P("M7,8.5 L12,3.5 L17,8.5 M7,15.5 L12,20.5 L17,15.5 M4,12 H20");
    /// <summary>Alle reduzieren: Pfeile zueinander.</summary>
    public static readonly Geometry CollapseAll = P("M7,3.5 L12,8.5 L17,3.5 M7,20.5 L12,15.5 L17,20.5 M4,12 H20");
    public static readonly Geometry Plus = P("M12,5 V19 M5,12 H19");
    public static readonly Geometry Edit = P("M4,20 V16 L15,5 L19,9 L8,20 Z M12.5,7.5 L16.5,11.5");
    public static readonly Geometry Delete = P("M4,7 H20 M9,7 V4 H15 V7 M6,7 L7,20 H17 L18,7 M10,11 V16 M14,11 V16");
    public static readonly Geometry Copy = P("M8.5,8.5 H19.5 V19.5 H8.5 Z M5,15.5 V4.5 H15.5");
    // Auge: weiche Mandelform mit Iris; „aus“ = gleiche Form, schräg durchgestrichen.
    public static readonly Geometry Eye = P("M2.5,12 C4.8,7.6 8.2,5.5 12,5.5 C15.8,5.5 19.2,7.6 21.5,12 C19.2,16.4 15.8,18.5 12,18.5 C8.2,18.5 4.8,16.4 2.5,12 Z M12,8.75 A3.25,3.25 0 1 1 11.99,8.75 Z");
    public static readonly Geometry EyeOff = P("M2.5,12 C4.8,7.6 8.2,5.5 12,5.5 C15.8,5.5 19.2,7.6 21.5,12 C19.2,16.4 15.8,18.5 12,18.5 C8.2,18.5 4.8,16.4 2.5,12 Z M12,8.75 A3.25,3.25 0 1 1 11.99,8.75 Z M4,3.5 L20,20.5");
    public static readonly Geometry Lock = P("M5,11 H19 V20.5 H5 Z M8,11 V8 A4,4 0 0 1 16,8 V11 M12,14.5 V17");
    public static readonly Geometry Search = P("M10.5,4 A6.5,6.5 0 1 1 10.49,4 Z M15.3,15.3 L20,20");
    public static readonly Geometry Star = P("M12,3 L14.6,8.9 L21,9.4 L16.1,13.6 L17.6,20 L12,16.6 L6.4,20 L7.9,13.6 L3,9.4 L9.4,8.9 Z");
    public static readonly Geometry User = P("M12,4 A4,4 0 1 1 11.99,4 Z M4.5,20.5 C5,15.5 19,15.5 19.5,20.5");
    public static readonly Geometry Refresh = P("M19.5,12 A7.5,7.5 0 1 1 17.3,6.7 M19.5,3.5 V7.5 H15.5");
    public static readonly Geometry Key = P("M8,10 A4,4 0 1 1 7.99,10 Z M11.5,12 H21 M18,12 V15.5 M15,12 V14.5");
    public static readonly Geometry Domain = P("M3,11 L12,4 L21,11 M5.5,9.5 V20 H18.5 V9.5 M10,20 V14.5 H14 V20");
    public static readonly Geometry Host = P("M4,4.5 H20 V10 H4 Z M4,14 H20 V19.5 H4 Z M7.5,7.25 H8.5 M7.5,16.75 H8.5");
    public static readonly Geometry Link = P("M10,14 L14,10 M8.5,11.5 L6.5,13.5 A3.5,3.5 0 0 0 11.5,18.5 L13.5,16.5 M15.5,12.5 L17.5,10.5 A3.5,3.5 0 0 0 12.5,5.5 L10.5,7.5");
    public static readonly Geometry ArrowUp = P("M12,19 V5 M6,11 L12,5 L18,11");
    public static readonly Geometry Home = P("M4,11 L12,4 L20,11 M6,9.5 V20 H18 V9.5");
    public static readonly Geometry Download = P("M12,4 V15 M7,10 L12,15 L17,10 M5,20 H19");
    public static readonly Geometry Upload = P("M12,15 V4 M7,9 L12,4 L17,9 M5,20 H19");
    public static readonly Geometry File = P("M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19");
    public static readonly Geometry FileNew = P("M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19 M12.5,11.5 V17.5 M9.5,14.5 H15.5");
    public static readonly Geometry Open = P("M3,6.5 H9.5 L11.5,9 H19 V11 M3,19 V6.5 M3,19 L6,11 H21.5 L18.5,19 Z");
    public static readonly Geometry Notes = P("M5,3.5 H19 V20.5 H5 Z M8.5,8 H15.5 M8.5,12 H15.5 M8.5,16 H12.5");
    public static readonly Geometry Info = P("M12,3 A9,9 0 1 1 11.99,3 Z M12,11 V16.5 M12,7.75 V8.25");
    public static readonly Geometry Close = P("M6,6 L18,18 M18,6 L6,18");
    public static readonly Geometry ChevronRight = P("M9,5 L16,12 L9,19");
    public static readonly Geometry Credentials = P("M8,3.5 A3,3 0 1 1 7.99,3.5 Z M2.5,16 C3,11.5 13,11.5 13.5,16 M16.5,13 A2.5,2.5 0 1 1 16.49,13 Z M18.5,15.5 L22,19 M20.5,17.5 L19.5,18.5");
    public static readonly Geometry Density = P("M4,6 H20 M4,12 H20 M4,18 H20");
    public static readonly Geometry ChevronDown = P("M6,9 L12,15 L18,9");
    public static readonly Geometry Clipboard = P("M8,4.5 H5 V21 H19 V4.5 H16 M8.5,3 H15.5 V6.5 H8.5 Z");
    public static readonly Geometry Port = P("M5,5 H19 V15 H5 Z M8,15 V19 H16 V15 M9,8.5 V11.5 M12,8.5 V11.5 M15,8.5 V11.5");

    // Ordner (gefüllt gezeichnet): geschlossen und aufgeklappt
    public static readonly Geometry FolderClosed = P("M3,5.5 H9.5 L11.5,8 H21 V19 H3 Z M3,10.5 H21");
    public static readonly Geometry FolderOpen = P("M3,19 V5.5 H9.5 L11.5,8 H19 V10.5 H6 Z M3,19 L6,10.5 H22 L18.75,19 Z");

    // Zusätzliche Symbole für die freie Auswahl
    public static readonly Geometry Building = P("M4,21 V4 H14 V21 M14,9 H20 V21 M2.5,21 H21.5 M7,7.5 H8.5 M10,7.5 H11.5 M7,11 H8.5 M10,11 H11.5 M7,14.5 H8.5 M10,14.5 H11.5 M16.5,12.5 H17.5 M16.5,16 H17.5");
    // Datenquellen im Startassistenten (eigene Zeichnungen, keine Herstellerlogos).
    /// <summary>Lokale, verschlüsselte Datei: Dokument mit Schloss.</summary>
    public static readonly Geometry LocalVault = P("M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19 M9.5,14.5 H15.5 V19 H9.5 Z M10.75,14.5 V12.75 C10.75,10.6 14.25,10.6 14.25,12.75 V14.5");
    /// <summary>PostgreSQL: Elefantenkopf mit Rüssel.</summary>
    public static readonly Geometry PostgreSqlMark = P("M9,5 C5,4 3,7 4,10.5 C4.8,13 7,13.5 9,12.5 M9,5 C10.5,3.8 13.5,3.6 15.5,4.5 C18.5,5.8 19.5,9.5 18,12.5 C17.2,14 16.5,15 16.5,17 V19.5 C16.5,20.8 15,21 14.5,19.8 M9,12.5 C10.5,14 12.5,14.5 14,13.8 M14.2,8.6 L14.25,8.6");
    /// <summary>Microsoft SQL Server: Datenbank-Stapel mit Fahne.</summary>
    public static readonly Geometry SqlServerMark = P("M4,7 C4,4.6 16,4.6 16,7 C16,9.4 4,9.4 4,7 Z M4,7 V18 C4,20.4 16,20.4 16,18 V7 M4,12.5 C4,14.9 16,14.9 16,12.5 M19.5,3 V14 M19.5,3.5 L22,5.5 L19.5,7.5");
    public static readonly Geometry Database = P("M5,6 C5,3.3 19,3.3 19,6 C19,8.7 5,8.7 5,6 Z M5,6 V18 C5,20.7 19,20.7 19,18 V6 M5,12 C5,14.7 19,14.7 19,12");
    public static readonly Geometry Cloud = P("M7,18.5 H17.5 A4,4 0 0 0 17.2,10.5 A5.5,5.5 0 0 0 6.6,11.6 A3.5,3.5 0 0 0 7,18.5 Z");
    public static readonly Geometry Certificate = P("M4,4.5 H20 V15.5 H14 M10,15.5 H4 Z M7,8 H17 M7,11 H12 M12,16.5 A2.5,2.5 0 1 0 17,16.5 A2.5,2.5 0 1 0 12,16.5 M13,18.5 V21.5 L14.5,20.5 L16,21.5 V18.5");
    public static readonly Geometry Power = P("M12,3 V11.5 M7.4,6.3 A7.5,7.5 0 1 0 16.6,6.3");
    public static readonly Geometry Shield = P("M12,3 L19.5,6 V11.5 C19.5,16 16.5,19.5 12,21 C7.5,19.5 4.5,16 4.5,11.5 V6 Z M9,12 L11.2,14.2 L15.2,10");
    public static readonly Geometry Firewall = P("M3,5 H21 V19 H3 Z M3,9.67 H21 M3,14.33 H21 M9,5 V9.67 M15,5 V9.67 M6,9.67 V14.33 M12,9.67 V14.33 M18,9.67 V14.33 M9,14.33 V19 M15,14.33 V19");
    public static readonly Geometry Switch = P("M2.5,8 H21.5 V16 H2.5 Z M6,12 H6.5 M9,12 H9.5 M12,12 H12.5 M15,12 H15.5 M18,11 V13");
    public static readonly Geometry Router = P("M3,13.5 H21 V19.5 H3 Z M7,16.5 H7.5 M10,16.5 H10.5 M12,13.5 V9.5 M8,6.5 A5.5,5.5 0 0 1 16,6.5 M9.8,8.4 A3,3 0 0 1 14.2,8.4");
    public static readonly Geometry Wifi = P("M2.5,9 C7.5,4 16.5,4 21.5,9 M5.5,12.5 C9,9 15,9 18.5,12.5 M8.5,16 C10.5,14 13.5,14 15.5,16 M12,19.5 V19.6");
    public static readonly Geometry Laptop = P("M5,5.5 H19 V15.5 H5 Z M2.5,18.5 H21.5");
    public static readonly Geometry Printer = P("M7,9 V3.5 H17 V9 M7,17 H4 V9 H20 V17 H17 M7,14 H17 V20.5 H7 Z");
    public static readonly Geometry Camera = P("M3,7.5 H15 V16.5 H3 Z M15,10.5 L21,7.5 V16.5 L15,13.5");
    public static readonly Geometry Phone = P("M7.5,3 H16.5 V21 H7.5 Z M11,18 H13");
    public static readonly Geometry Storage = P("M3,13 L5.5,5 H18.5 L21,13 V19 H3 Z M3,13 H21 M16,16 H17.5");
    public static readonly Geometry Layers = P("M12,3 L21,8 L12,13 L3,8 Z M3,12 L12,17 L21,12 M3,16 L12,21 L21,16");
    public static readonly Geometry Users = P("M9,4.5 A3.5,3.5 0 1 1 8.99,4.5 Z M2.5,20 C3,14.5 15,14.5 15.5,20 M15.5,4.7 A3.3,3.3 0 0 1 15.5,11.3 M18,14.8 C20,15.4 21.3,17.3 21.5,20");
    public static readonly Geometry Briefcase = P("M3,8 H21 V20 H3 Z M8.5,8 V5 H15.5 V8 M3,13 H21");
    public static readonly Geometry MapPin = P("M12,21 C12,21 5,14.5 5,9.5 A7,7 0 0 1 19,9.5 C19,14.5 12,21 12,21 Z M12,7 A2.5,2.5 0 1 1 11.99,7 Z");
    public static readonly Geometry Mail = P("M3,5.5 H21 V18.5 H3 Z M3,6 L12,13 L21,6");
    public static readonly Geometry Code = P("M8.5,7 L3.5,12 L8.5,17 M15.5,7 L20.5,12 L15.5,17 M13.5,5 L10.5,19");
    public static readonly Geometry Bed = P("M3,19 V6 M3,15 H21 V19 M21,15 V12 A2.5,2.5 0 0 0 18.5,9.5 H11 V15 M7,10 A1.75,1.75 0 1 1 6.99,10 Z");
    public static readonly Geometry Mountain = P("M2.5,19.5 L9,7.5 L13,14 L16,9.5 L21.5,19.5 Z M7.2,10.8 L9,12 L10.6,10.4");
    public static readonly Geometry Tent = P("M12,4 L3,20 H21 Z M12,4 V20 M9,20 L12,14 L15,20");
    public static readonly Geometry Tag = P("M3,3 H11 L21,13 L13,21 L3,11 Z M7.5,7.5 H8");

    // Weitere Sitzungstypen (eigene Zeichnungen, keine Herstellerlogos)
    /// <summary>Telnet: Terminal mit „T“.</summary>
    public static readonly Geometry Telnet = P("M3,4.5 H21 V19.5 H3 Z M7,8.5 H13 M10,8.5 V15.5 M14.5,15.5 H17.5");
    /// <summary>Seriell: Sub-D-Stecker mit Pins.</summary>
    public static readonly Geometry Serial = P("M2.5,8 H21.5 L19.5,16.5 H4.5 Z M7,11 H7.6 M10,11 H10.6 M13.4,11 H14 M16.4,11 H17 M8.5,13.75 H9.1 M11.7,13.75 H12.3 M14.9,13.75 H15.5");
    /// <summary>PowerShell: schräges Feld mit Eingabeaufforderung.</summary>
    public static readonly Geometry PowerShell = P("M5.5,5 H21.5 L18.5,19 H2.5 Z M8,9 L11.5,12 L7.5,15 M12.5,15 H15.5");
    /// <summary>Zugangsdaten: Ausweiskarte.</summary>
    public static readonly Geometry CredentialCard = P("M3,5.5 H21 V18.5 H3 Z M8,9 A2,2 0 1 1 7.99,9 Z M5,16 C5.5,13 10.5,13 11,16 M13.5,10 H18.5 M13.5,13.5 H17");
    /// <summary>Dokument mit Textzeilen.</summary>
    public static readonly Geometry Document = P("M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19 M9,12 H16 M9,15 H16 M9,18 H13");
    /// <summary>FTP: Ordner mit Pfeilen hoch/runter.</summary>
    public static readonly Geometry Ftp = P("M3,5.5 H9.5 L11.5,8 H21 V19 H3 Z M9.5,17 V11.5 M7.5,13.5 L9.5,11.5 L11.5,13.5 M14.5,11.5 V17 M12.5,15 L14.5,17 L16.5,15");
    /// <summary>Mosh: Terminal mit Welle (instabile Leitung).</summary>
    public static readonly Geometry Mosh = P("M3,4.5 H21 V19.5 H3 Z M6,12.5 C7.5,9.5 9,9.5 10.5,12.5 C12,15.5 13.5,15.5 15,12.5 C16,10.5 17,10 18,10.5");
    /// <summary>VM-Konsole: Bildschirm mit Würfel.</summary>
    public static readonly Geometry VmConsole = P("M3,4.5 H21 V16 H3 Z M8.5,20 H15.5 M12,16 V20 M12,6.5 L15.5,8.25 V12 L12,13.75 L8.5,12 V8.25 Z M8.5,8.25 L12,10 L15.5,8.25 M12,10 V13.75");
    /// <summary>iDRAC/iLO/IPMI: Management-Chip.</summary>
    public static readonly Geometry Bmc = P("M7,7 H17 V17 H7 Z M10,10 H14 V14 H10 Z M9.5,3 V7 M14.5,3 V7 M9.5,17 V21 M14.5,17 V21 M3,9.5 H7 M3,14.5 H7 M17,9.5 H21 M17,14.5 H21");
    /// <summary>Windows-Freigabe: Ordner am Netz.</summary>
    public static readonly Geometry Share = P("M3,3.5 H8.5 L10.5,6 H21 V14.5 H3 Z M12,14.5 V18 M3,20.5 H9.5 M14.5,20.5 H21 M9.5,18 H14.5 V21 H9.5 Z");
    /// <summary>Splashtop: Bildschirm mit Tropfen.</summary>
    public static readonly Geometry Splashtop = P("M3,4.5 H21 V16 H3 Z M8.5,20 H15.5 M12,16 V20 M12,6.5 C10.6,8.4 9.6,9.7 9.6,11 A2.4,2.4 0 0 0 14.4,11 C14.4,9.7 13.4,8.4 12,6.5 Z");
    /// <summary>RustDesk: Bildschirm mit Pfeil nach rechts.</summary>
    public static readonly Geometry RustDesk = P("M3,4.5 H21 V16 H3 Z M8.5,20 H15.5 M12,16 V20 M7.5,10.25 H15.5 M12.75,7.5 L15.5,10.25 L12.75,13");
    /// <summary>Chrome Remote Desktop: Bildschirm mit Kreis.</summary>
    public static readonly Geometry RemoteBrowser = P("M3,4.5 H21 V16 H3 Z M8.5,20 H15.5 M12,16 V20 M12,6.75 A3.5,3.5 0 1 1 11.99,6.75 Z M12,8.75 A1.5,1.5 0 1 1 11.99,8.75 Z");
    /// <summary>X2Go: Bildschirm mit X.</summary>
    public static readonly Geometry X2Go = P("M3,4.5 H21 V16 H3 Z M8.5,20 H15.5 M12,16 V20 M9.5,7.5 L14.5,13 M14.5,7.5 L9.5,13");
    /// <summary>NoMachine: Bildschirm mit N.</summary>
    public static readonly Geometry NoMachine = P("M3,4.5 H21 V16 H3 Z M8.5,20 H15.5 M12,16 V20 M9.5,13 V7.5 L14.5,13 V7.5");
    /// <summary>Citrix: Bildschirm mit App-Kacheln.</summary>
    public static readonly Geometry Citrix = P("M3,4.5 H21 V16 H3 Z M8.5,20 H15.5 M12,16 V20 M8,7.5 H11 V9.5 H8 Z M13,7.5 H16 V9.5 H13 Z M8,11 H11 V13 H8 Z M13,11 H16 V13 H13 Z");
    /// <summary>Container: Würfel.</summary>
    public static readonly Geometry Container = P("M12,3 L20,7.5 V16.5 L12,21 L4,16.5 V7.5 Z M4,7.5 L12,12 L20,7.5 M12,12 V21");
    /// <summary>Cloud-Shell: Wolke mit Eingabeaufforderung.</summary>
    public static readonly Geometry CloudShell = P("M7,18.5 H17.5 A4,4 0 0 0 17.2,10.5 A5.5,5.5 0 0 0 6.6,11.6 A3.5,3.5 0 0 0 7,18.5 Z M9.5,13 L11.5,14.5 L9.5,16 M12.75,16 H14.75");
    /// <summary>Unbekannter Typ (aus einer neueren Version).</summary>
    public static readonly Geometry UnknownType = P("M12,3 A9,9 0 1 1 11.99,3 Z M9.5,9.5 C9.5,6.5 14.5,6.5 14.5,9.5 C14.5,11.5 12,11.5 12,13.5 M12,16.5 V17");

    public static Geometry ForType(ConnectionType t) => t switch
    {
        ConnectionType.Rdp => Rdp,
        ConnectionType.Ssh => Ssh,
        ConnectionType.Web => Web,
        ConnectionType.Vnc => Vnc,
        ConnectionType.TeamViewer => TeamViewer,
        ConnectionType.AnyDesk => AnyDesk,
        ConnectionType.Telnet => Telnet,
        ConnectionType.Serial => Serial,
        ConnectionType.PowerShell => PowerShell,
        ConnectionType.Credential => CredentialCard,
        ConnectionType.Document => Document,
        ConnectionType.Ftp => Ftp,
        ConnectionType.Mosh => Mosh,
        ConnectionType.VmConsole => VmConsole,
        ConnectionType.Ipmi => Bmc,
        ConnectionType.Database => Database,
        ConnectionType.Smb => Share,
        ConnectionType.Splashtop => Splashtop,
        ConnectionType.RustDesk => RustDesk,
        ConnectionType.ChromeRemoteDesktop => RemoteBrowser,
        ConnectionType.X2Go => X2Go,
        ConnectionType.NoMachine => NoMachine,
        ConnectionType.Citrix => Citrix,
        ConnectionType.Container => Container,
        ConnectionType.CloudShell => CloudShell,
        ConnectionType.WinBox => Router,
        ConnectionType.Certificate => Certificate,
        _ => UnknownType,
    };

    // Typ-Farben (auf hellem und dunklem Hintergrund lesbar)
    public static readonly IBrush FolderBrush = Palette.Brush(Palette.Folder);
    public static readonly IBrush RdpBrush = Palette.Brush(Palette.Rdp);
    public static readonly IBrush SshBrush = Palette.Brush(Palette.Ssh);
    public static readonly IBrush WebBrush = Palette.Brush(Palette.Web);
    public static readonly IBrush VncBrush = Palette.Brush(Palette.Teal);
    public static readonly IBrush TeamViewerBrush = Palette.Brush(Palette.Blue);
    public static readonly IBrush AnyDeskBrush = Palette.Brush(Palette.Red);
    public static readonly IBrush LocalSourceBrush = Palette.Brush(Palette.Green);
    public static readonly IBrush PostgreSqlBrush = Palette.Brush(Palette.Blue);
    public static readonly IBrush SqlServerBrush = Palette.Brush(Palette.Red);
    public static readonly IBrush FavoriteBrush = Palette.Brush(Palette.Favorite);
    public static readonly IBrush OrangeBrush = Palette.Brush(Palette.Orange);
    public static readonly IBrush SlateBrush = Palette.Brush(Palette.Slate);

    public static IBrush BrushForType(ConnectionType t) => t switch
    {
        ConnectionType.Rdp => RdpBrush,
        ConnectionType.Ssh => SshBrush,
        ConnectionType.Web => WebBrush,
        ConnectionType.Vnc => VncBrush,
        ConnectionType.TeamViewer => TeamViewerBrush,
        ConnectionType.AnyDesk => AnyDeskBrush,
        ConnectionType.Telnet or ConnectionType.Container => VncBrush,
        ConnectionType.Serial or ConnectionType.Ftp or ConnectionType.RustDesk or ConnectionType.NoMachine => OrangeBrush,
        ConnectionType.PowerShell or ConnectionType.Database or ConnectionType.ChromeRemoteDesktop or ConnectionType.CloudShell => TeamViewerBrush,
        ConnectionType.Credential or ConnectionType.Smb => FolderBrush,
        ConnectionType.Mosh or ConnectionType.X2Go => SshBrush,
        ConnectionType.VmConsole or ConnectionType.Splashtop => VncBrush,
        ConnectionType.Ipmi => AnyDeskBrush,
        ConnectionType.Citrix => WebBrush,
        ConnectionType.WinBox => AnyDeskBrush,
        ConnectionType.Certificate => FolderBrush,
        _ => SlateBrush,
    };

    private static Geometry P(string data) => StreamGeometry.Parse(data);
}
