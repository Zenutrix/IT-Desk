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
}

public static class ConnectionTypeInfo
{
    public static string DisplayName(ConnectionType t) => t switch
    {
        ConnectionType.Rdp => "RDP",
        ConnectionType.Ssh => "SSH",
        ConnectionType.Web => "Web",
        ConnectionType.Vnc => "VNC",
        ConnectionType.TeamViewer => "TeamViewer",
        ConnectionType.AnyDesk => "AnyDesk",
        _ => t.ToString(),
    };

    public static int? DefaultPort(ConnectionType t) => t switch
    {
        ConnectionType.Rdp => 3389,
        ConnectionType.Ssh => 22,
        ConnectionType.Vnc => 5900,
        _ => null,
    };

    /// <summary>Verbindung über eine Fernwartungs-ID statt Host (TeamViewer, AnyDesk).</summary>
    public static bool UsesRemoteId(ConnectionType t) => t is ConnectionType.TeamViewer or ConnectionType.AnyDesk;

    /// <summary>Typ hat einen Port.</summary>
    public static bool HasPort(ConnectionType t) => DefaultPort(t) is not null;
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

    /// <summary>
    /// Felder aus dem verschlüsselten Datensatz, die diese Programmversion nicht kennt (von einer neueren Version geschrieben).
    /// Sie werden beim Speichern unverändert mitgeschrieben, damit sie nicht verloren gehen (siehe docs/UPDATES.md).
    /// </summary>
    public IReadOnlyDictionary<string, System.Text.Json.JsonElement>? UnknownFields { get; set; }
}

public sealed class Folder : ItemBase
{
    public Guid? ParentId { get; set; }

    /// <summary>Hervorhebung für SSH-Sitzungen in diesem Ordner (und Unterordnern), die selbst „Standard“ verwenden.</summary>
    public HighlightMode HighlightMode { get; set; }
    public Guid? HighlightSetId { get; set; }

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

    /// <summary>RD-Gateway („host“ oder „host:port“); gesetzt = Verbindung startet extern (mstsc / FreeRDP).</summary>
    public string? RdpGateway { get; set; }

    /// <summary>Eigener Benutzer für das Gateway (z. B. „DOMÄNE\benutzer“); null = Anmeldedaten der Sitzung.</summary>
    public string? RdpGatewayUsername { get; set; }

    /// <summary>Wo der Ton der Sitzung abgespielt wird.</summary>
    public RdpAudioMode RdpAudio { get; set; }

    /// <summary>Lokale Laufwerke im Server bereitstellen.</summary>
    public bool RdpRedirectDrives { get; set; }

    /// <summary>Lokale Drucker umleiten (nur extern möglich).</summary>
    public bool RdpRedirectPrinters { get; set; }

    /// <summary>Smartcards umleiten.</summary>
    public bool RdpRedirectSmartCards { get; set; }

    /// <summary>Alle Monitore verwenden (nur extern möglich).</summary>
    public bool RdpMultiMonitor { get; set; }

    /// <summary>Windows-Taste, Alt+Tab usw. an den Server senden, solange der Tab den Fokus hat (Windows).</summary>
    public bool RdpSystemKeys { get; set; }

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

    /// <summary>Schlüsseldatei und mehrere Jump-Hosts (null = nichts davon).</summary>
    public SshExtras? SshExtras { get; set; }

    /// <summary>Abweichende Terminal-Darstellung für diese Sitzung (null = globale Einstellung).</summary>
    public TerminalProfile? TerminalOverride { get; set; }

    public Entry Clone()
    {
        var c = (Entry)MemberwiseClone();
        c.PortForwards = PortForwards.ConvertAll(p => p.Clone());
        c.SshExtras = SshExtras?.Clone();
        c.TerminalOverride = TerminalOverride?.Clone();
        return c;
    }

    /// <summary>Host, URL bzw. Fernwartungs-ID zur Anzeige.</summary>
    public string? Target => Type == ConnectionType.Web ? Url : Host;
}

/// <summary>Ton einer RDP-Sitzung: lokal abspielen, auf dem Server lassen oder aus.</summary>
public enum RdpAudioMode
{
    Local = 0,
    Remote = 1,
    Off = 2,
}

/// <summary>Was beim Speichern eines Eintrags mit dem Passwort passieren soll.</summary>
public readonly record struct PasswordChange(PasswordChangeKind Kind, string? Value = null)
{
    public static PasswordChange Keep => new(PasswordChangeKind.Keep);
    public static PasswordChange Clear => new(PasswordChangeKind.Clear);
    public static PasswordChange Set(string value) => new(PasswordChangeKind.Set, value);
}

public enum PasswordChangeKind { Keep, Set, Clear }
