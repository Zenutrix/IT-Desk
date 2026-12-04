namespace ITDesk.Core;

/// <summary>Art einer Sitzung. Neue Protokolle werden hier ergänzt.</summary>
public enum ConnectionType
{
    Rdp = 0,
    Ssh = 1,
    Web = 2,
    Vnc = 3,
    TeamViewer = 4,
    AnyDesk = 5,

    // Ab hier: neue Typen. Werte nie umnummerieren – sie werden als Zahl gespeichert (siehe ConnectionTypeInfo.LegacyMax).
    Telnet = 6,
    Serial = 7,
    PowerShell = 8,
    /// <summary>Zugangsdaten ohne Verbindung (Konto, WLAN-Schlüssel, Lizenz, PIN).</summary>
    Credential = 9,
    /// <summary>Dokument / Notiz mit Markdown-Text.</summary>
    Document = 10,
    Ftp = 11,
    Mosh = 12,
    /// <summary>VM-Konsole: Proxmox/ESXi (Web) oder Hyper-V (vmconnect).</summary>
    VmConsole = 13,
    /// <summary>Out-of-Band: iDRAC / iLO / IPMI (Weboberfläche, optional Seriell über LAN).</summary>
    Ipmi = 14,
    Database = 15,
    Smb = 16,
    Splashtop = 17,
    RustDesk = 18,
    ChromeRemoteDesktop = 19,
    X2Go = 20,
    NoMachine = 21,
    Citrix = 22,
    /// <summary>Terminal in einem Container (docker exec / kubectl exec).</summary>
    Container = 23,
    /// <summary>Cloud-Zugang über CLI (Azure Bastion / AWS SSM).</summary>
    CloudShell = 24,
}

public static class ConnectionTypeInfo
{
    /// <summary>
    /// Höchster Typ, den auch ältere Versionen kennen. Neuere Typen werden im Datensatz als Zahl geschrieben:
    /// ältere Versionen lesen Zahlen auch bei unbekannten Werten, an einem unbekannten Namen würde das Laden scheitern.
    /// </summary>
    public const ConnectionType LegacyMax = ConnectionType.AnyDesk;

    /// <summary>Platzhalter für einen Typ, den diese Version nicht kennt (z. B. aus einer neueren Version).</summary>
    public const ConnectionType Unknown = (ConnectionType)(-1);

    public static bool IsKnown(ConnectionType t) => Enum.IsDefined(t);

    public static string DisplayName(ConnectionType t) => t switch
    {
        ConnectionType.Rdp => "RDP",
        ConnectionType.Ssh => "SSH",
        ConnectionType.Web => "Web",
        ConnectionType.Vnc => "VNC",
        ConnectionType.TeamViewer => "TeamViewer",
        ConnectionType.AnyDesk => "AnyDesk",
        ConnectionType.Telnet => "Telnet",
        ConnectionType.Serial => "Seriell",
        ConnectionType.PowerShell => "PowerShell",
        ConnectionType.Credential => "Zugangsdaten",
        ConnectionType.Document => "Dokument",
        ConnectionType.Ftp => "FTP",
        ConnectionType.Mosh => "Mosh",
        ConnectionType.VmConsole => "VM-Konsole",
        ConnectionType.Ipmi => "iDRAC/iLO/IPMI",
        ConnectionType.Database => "Datenbank",
        ConnectionType.Smb => "Freigabe (SMB)",
        ConnectionType.Splashtop => "Splashtop",
        ConnectionType.RustDesk => "RustDesk",
        ConnectionType.ChromeRemoteDesktop => "Chrome Remote Desktop",
        ConnectionType.X2Go => "X2Go",
        ConnectionType.NoMachine => "NoMachine",
        ConnectionType.Citrix => "Citrix",
        ConnectionType.Container => "Container",
        ConnectionType.CloudShell => "Cloud-Shell",
        _ => "Unbekannt",
    };

    public static int? DefaultPort(ConnectionType t) => t switch
    {
        ConnectionType.Rdp => 3389,
        ConnectionType.Ssh => 22,
        ConnectionType.Vnc => 5900,
        ConnectionType.Telnet => 23,
        ConnectionType.PowerShell => 5985,
        ConnectionType.Ftp => 21,
        ConnectionType.Mosh => 22,
        ConnectionType.X2Go => 22,
        ConnectionType.NoMachine => 4000,
        ConnectionType.Citrix => 1494,
        _ => null,
    };

    /// <summary>Verbindung über eine Fernwartungs-ID statt Host (TeamViewer, AnyDesk, RustDesk).</summary>
    public static bool UsesRemoteId(ConnectionType t) => t is ConnectionType.TeamViewer or ConnectionType.AnyDesk or ConnectionType.RustDesk;

    /// <summary>Typ hat einen Port.</summary>
    public static bool HasPort(ConnectionType t) => DefaultPort(t) is not null || t == ConnectionType.Database;

    /// <summary>Eintrag ohne Verbindung (nur Daten): Zugangsdaten und Dokumente.</summary>
    public static bool IsConnectionless(ConnectionType t) => t is ConnectionType.Credential or ConnectionType.Document;

    /// <summary>Ziel ist eine Adresse (URL) statt eines Hosts.</summary>
    public static bool UsesUrl(ConnectionType t) => t is ConnectionType.Web or ConnectionType.Ipmi or ConnectionType.VmConsole or ConnectionType.Credential;

    /// <summary>Ziel ist ein Host (bzw. Gerätename, Schnittstelle oder ID).</summary>
    public static bool UsesHost(ConnectionType t) => t is not (ConnectionType.Web or ConnectionType.Document or ConnectionType.Credential
        or ConnectionType.ChromeRemoteDesktop);

    /// <summary>Host ist Pflicht (sonst optional, z. B. bei iDRAC nur für SOL).</summary>
    public static bool RequiresHost(ConnectionType t) => UsesHost(t) && t is not (ConnectionType.Ipmi or ConnectionType.VmConsole or ConnectionType.Splashtop);

    /// <summary>Eingebettetes Terminal (eigener Tab) statt externem Programm.</summary>
    public static bool IsTerminal(ConnectionType t) => t is ConnectionType.Ssh or ConnectionType.Telnet or ConnectionType.Serial
        or ConnectionType.Container or ConnectionType.CloudShell;

    /// <summary>Ein Benutzername ist sinnvoll.</summary>
    public static bool HasUsername(ConnectionType t) => !UsesRemoteId(t) && t is not (ConnectionType.Document or ConnectionType.Serial
        or ConnectionType.Container or ConnectionType.Splashtop or ConnectionType.ChromeRemoteDesktop);

    /// <summary>Domäne (Windows-Anmeldung).</summary>
    public static bool HasDomain(ConnectionType t) => t is ConnectionType.Rdp or ConnectionType.PowerShell or ConnectionType.Smb or ConnectionType.Citrix;
}

/// <summary>Gemeinsame Metadaten für Ordner und Einträge (Versionierung für den späteren Sync).</summary>
public abstract class ItemBase
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Name { get; set; } = "";
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? UpdatedBy { get; set; }

    /// <summary>Gewähltes Symbol (Schlüssel aus dem Symbolkatalog der Oberfläche); null = Standard.</summary>
    public string? Icon { get; set; }

    /// <summary>Gewählte Farbe (Schlüssel aus der Farbpalette der Oberfläche); null = Standard.</summary>
    public string? Color { get; set; }
}

public sealed class Folder : ItemBase
{
    public Guid? ParentId { get; set; }

    public Folder Clone() => (Folder)MemberwiseClone();
}

/// <summary>Eine Sitzung (RDP/SSH/Web). Das Passwort wird separat verschlüsselt gespeichert.</summary>
public sealed class Entry : ItemBase
{
    public Guid? FolderId { get; set; }
    public ConnectionType Type { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? Username { get; set; }
    public string? Domain { get; set; }
    public string? Url { get; set; }
    public string? Description { get; set; }
    public string? Notes { get; set; }
    public bool IsFavorite { get; set; }

    /// <summary>Eigenes Bild als Symbol (z. B. Favicon einer Webseite), PNG, höchstens <see cref="MaxIconImageBytes"/>.</summary>
    public byte[]? IconImage { get; set; }

    public const int MaxIconImageBytes = 64 * 1024;

    /// <summary>True, wenn für den Eintrag ein Passwort hinterlegt ist (der Wert selbst wird nur bei Bedarf entschlüsselt).</summary>
    public bool HasPassword { get; set; }

    /// <summary>True, wenn ein OTP-Geheimnis (TOTP) hinterlegt ist; wird wie das Passwort getrennt verschlüsselt.</summary>
    public bool HasOtp { get; set; }

    // ---- RDP ----

    /// <summary>RDP extern (mstsc / FreeRDP) statt im eingebetteten Tab öffnen.</summary>
    public bool RdpExternal { get; set; }

    // ---- SSH ----

    /// <summary>SSH-Schlüssel aus der Schlüsselverwaltung der Datenquelle.</summary>
    public Guid? SshKeyId { get; set; }

    /// <summary>Andere SSH-Sitzung, über die verbunden wird (Jump-Host / ProxyJump).</summary>
    public Guid? JumpHostId { get; set; }

    /// <summary>Schlüssel aus dem laufenden SSH-Agent (Pageant / OpenSSH-Agent) verwenden.</summary>
    public bool UseAgent { get; set; }

    public List<PortForward> PortForwards { get; set; } = [];

    public HighlightMode HighlightMode { get; set; }
    public Guid? HighlightSetId { get; set; }

    // ---- Weitere Typen ----

    /// <summary>Typ-spezifische Einstellungen als Schlüssel/Wert (Seriell, Datenbank, VPN …), siehe <see cref="EntryOptions"/>.</summary>
    public Dictionary<string, string> Options { get; set; } = [];

    /// <summary>Felder aus einer neueren Version (JSON-Objekt), die diese Version nicht kennt – bleiben beim Speichern erhalten.</summary>
    public string? UnknownFields { get; set; }

    public Entry Clone()
    {
        var c = (Entry)MemberwiseClone();
        c.PortForwards = PortForwards.ConvertAll(p => p.Clone());
        c.Options = new Dictionary<string, string>(Options);
        return c;
    }

    /// <summary>Host, URL bzw. Fernwartungs-ID zur Anzeige.</summary>
    public string? Target => ConnectionTypeInfo.UsesUrl(Type) && !string.IsNullOrEmpty(Url) ? Url : Host;
}

/// <summary>Was beim Speichern eines Eintrags mit dem Passwort passieren soll.</summary>
public readonly record struct PasswordChange(PasswordChangeKind Kind, string? Value = null)
{
    public static PasswordChange Keep => new(PasswordChangeKind.Keep);
    public static PasswordChange Clear => new(PasswordChangeKind.Clear);
    public static PasswordChange Set(string value) => new(PasswordChangeKind.Set, value);
}

public enum PasswordChangeKind { Keep, Set, Clear }
