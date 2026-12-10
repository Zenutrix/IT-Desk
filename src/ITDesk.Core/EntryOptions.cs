using System.Globalization;

namespace ITDesk.Core;

/// <summary>
/// Typ-spezifische Einstellungen einer Sitzung. Sie liegen als Schlüssel/Wert in <see cref="Entry.Options"/>,
/// damit neue Typen ohne Formatänderung dazukommen können. Werte sind kurze Texte; unbekannte Schlüssel bleiben erhalten.
/// </summary>
public static class EntryOptions
{
    public const int MaxCount = 40;
    public const int MaxKeyLength = 40;
    public const int MaxValueLength = 500;

    // Allgemein
    /// <summary>MAC-Adresse für Wake-on-LAN (alle Verbindungstypen).</summary>
    public const string WolMac = "wol.mac";
    /// <summary>Broadcast-Adresse für Wake-on-LAN (leer = 255.255.255.255).</summary>
    public const string WolBroadcast = "wol.broadcast";
    /// <summary>Vor dem Verbinden aufwecken.</summary>
    public const string WolBefore = "wol.before";
    /// <summary>Webseite bzw. Web-Konsole im Standardbrowser statt im eingebetteten Tab öffnen.</summary>
    public const string WebExternal = "web.external";
    /// <summary>WinBox als eigenes Fenster statt im Tab (Windows).</summary>
    public const string WinBoxExternal = "winbox.external";
    /// <summary>Terminal-Sitzung (SSH, Container, Cloud-Shell, Datenbank-Client) im eigenen Fenster statt im Tab.</summary>
    public const string LaunchExternal = "launch.external";
    /// <summary>
    /// SSH-Agent an den Server weiterreichen (<c>ssh -A</c>). Das eingebettete Terminal kann das nicht (SSH.NET bietet dafür
    /// keine Schnittstelle); solche Sitzungen starten deshalb im externen Terminal.
    /// </summary>
    public const string SshAgentForwarding = "ssh.agent";

    /// <summary>Typen, für die <see cref="LaunchExternal"/> gilt (RDP, Web und WinBox haben eigene Schalter).</summary>
    public static bool SupportsLaunchExternal(ConnectionType type) =>
        type is ConnectionType.Ssh or ConnectionType.Container or ConnectionType.CloudShell or ConnectionType.Database;
    /// <summary>VPN vor der Sitzung: rasdial | wireguard | openvpn.</summary>
    public const string VpnKind = "vpn.kind";
    /// <summary>Name des VPN-Profils (rasdial/OpenVPN) bzw. Pfad der WireGuard-Konfiguration.</summary>
    public const string VpnProfile = "vpn.profile";

    // Telnet
    /// <summary>Benutzername/Passwort bei der Anmeldeaufforderung automatisch senden.</summary>
    public const string TelnetAutoLogin = "telnet.autologin";

    // Seriell
    public const string SerialBaud = "serial.baud";
    public const string SerialDataBits = "serial.databits";
    public const string SerialParity = "serial.parity";
    public const string SerialStopBits = "serial.stopbits";
    public const string SerialFlow = "serial.flow";
    public const string SerialNewline = "serial.newline";
    public const string SerialLocalEcho = "serial.echo";

    // PowerShell
    public const string PsUseSsl = "ps.ssl";

    // FTP
    /// <summary>plain | explicit (AUTH TLS) | implicit (FTPS, Port 990).</summary>
    public const string FtpSecurity = "ftp.security";

    // VM-Konsole
    /// <summary>proxmox | esxi | hyperv.</summary>
    public const string VmPlatform = "vm.platform";
    /// <summary>Name der VM (Hyper-V) bzw. VM-ID (Proxmox).</summary>
    public const string VmName = "vm.name";
    /// <summary>Proxmox-Knoten.</summary>
    public const string VmNode = "vm.node";

    // Datenbank
    /// <summary>sqlserver | postgresql | mysql.</summary>
    public const string DbEngine = "db.engine";
    /// <summary>ssms | sqlcmd | psql | pgadmin | mysql | dbeaver.</summary>
    public const string DbClient = "db.client";
    public const string DbName = "db.name";

    // SMB
    public const string SmbShare = "smb.share";

    // Citrix / X2Go
    public const string CitrixApp = "citrix.app";
    public const string X2GoCommand = "x2go.command";

    // Container
    /// <summary>docker | kubectl.</summary>
    public const string ContainerRuntime = "ctr.runtime";
    public const string ContainerContext = "ctr.context";
    public const string ContainerNamespace = "ctr.namespace";
    public const string ContainerName = "ctr.container";
    public const string ContainerShell = "ctr.shell";

    // Cloud
    /// <summary>azure | aws.</summary>
    public const string CloudProvider = "cloud.provider";
    public const string CloudBastion = "cloud.bastion";
    public const string CloudResourceGroup = "cloud.group";
    public const string CloudProfile = "cloud.profile";
    public const string CloudRegion = "cloud.region";

    public static string? Get(this Entry e, string key) =>
        e.Options.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    public static bool GetBool(this Entry e, string key) => e.Get(key) is "1" or "true";

    public static int? GetInt(this Entry e, string key) =>
        int.TryParse(e.Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>Wert setzen; leer oder null entfernt den Schlüssel.</summary>
    public static void Set(this Entry e, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) e.Options.Remove(key);
        else e.Options[key] = value.Trim();
    }

    public static void SetBool(this Entry e, string key, bool value) => e.Set(key, value ? "1" : null);

    /// <summary>Für die Speicherung: nur gültige, kurze Schlüssel/Werte, begrenzte Anzahl.</summary>
    public static Dictionary<string, string>? Sanitize(IReadOnlyDictionary<string, string>? options)
    {
        if (options is null || options.Count == 0) return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in options.OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            if (result.Count >= MaxCount) break;
            if (!IsValidKey(k) || string.IsNullOrWhiteSpace(v) || v.Length > MaxValueLength || v.Any(c => char.IsControl(c))) continue;
            result[k] = v.Trim();
        }
        return result.Count == 0 ? null : result;
    }

    public static bool IsValidKey(string? key) =>
        key is { Length: > 0 and <= MaxKeyLength } && key.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '_' or '-');
}

public enum SerialParity { None, Odd, Even, Mark, Space }

public enum SerialStopBits { One, OnePointFive, Two }

public enum SerialFlowControl { None, XonXoff, RtsCts }

/// <summary>Was die Enter-Taste an das Gerät sendet.</summary>
public enum SerialNewline { Cr, CrLf, Lf }

/// <summary>Einstellungen einer seriellen Konsole (Standard 9600 8N1 ohne Flusssteuerung).</summary>
public sealed record SerialSettings(
    int BaudRate = 9600,
    int DataBits = 8,
    SerialParity Parity = SerialParity.None,
    SerialStopBits StopBits = SerialStopBits.One,
    SerialFlowControl Flow = SerialFlowControl.None,
    SerialNewline Newline = SerialNewline.Cr,
    bool LocalEcho = false)
{
    public static readonly int[] CommonBaudRates = [1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600];

    public static SerialSettings From(Entry e) => new(
        e.GetInt(EntryOptions.SerialBaud) is int b and > 0 and <= 4_000_000 ? b : 9600,
        e.GetInt(EntryOptions.SerialDataBits) is int d and >= 5 and <= 8 ? d : 8,
        ParseEnum(e.Get(EntryOptions.SerialParity), SerialParity.None),
        ParseEnum(e.Get(EntryOptions.SerialStopBits), SerialStopBits.One),
        ParseEnum(e.Get(EntryOptions.SerialFlow), SerialFlowControl.None),
        ParseEnum(e.Get(EntryOptions.SerialNewline), SerialNewline.Cr),
        e.GetBool(EntryOptions.SerialLocalEcho));

    public void ApplyTo(Entry e)
    {
        e.Set(EntryOptions.SerialBaud, BaudRate == 9600 ? null : BaudRate.ToString(CultureInfo.InvariantCulture));
        e.Set(EntryOptions.SerialDataBits, DataBits == 8 ? null : DataBits.ToString(CultureInfo.InvariantCulture));
        e.Set(EntryOptions.SerialParity, Parity == SerialParity.None ? null : Parity.ToString());
        e.Set(EntryOptions.SerialStopBits, StopBits == SerialStopBits.One ? null : StopBits.ToString());
        e.Set(EntryOptions.SerialFlow, Flow == SerialFlowControl.None ? null : Flow.ToString());
        e.Set(EntryOptions.SerialNewline, Newline == SerialNewline.Cr ? null : Newline.ToString());
        e.SetBool(EntryOptions.SerialLocalEcho, LocalEcho);
    }

    /// <summary>Kurzform wie „9600 8N1“.</summary>
    public string Summary => $"{BaudRate.ToString(CultureInfo.InvariantCulture)} {DataBits}{Parity.ToString()[0]}{StopBits switch { SerialStopBits.Two => "2", SerialStopBits.OnePointFive => "1.5", _ => "1" }}"
        + Flow switch { SerialFlowControl.XonXoff => " XON/XOFF", SerialFlowControl.RtsCts => " RTS/CTS", _ => "" };

    public string NewlineSequence => Newline switch { SerialNewline.CrLf => "\r\n", SerialNewline.Lf => "\n", _ => "\r" };

    private static T ParseEnum<T>(string? s, T fallback) where T : struct, Enum =>
        Enum.TryParse<T>(s, true, out var v) && Enum.IsDefined(v) ? v : fallback;

    /// <summary>Gültiger Name einer seriellen Schnittstelle (COM3, /dev/ttyUSB0, /dev/tty.usbserial-1410).</summary>
    public static bool IsValidPortName(string? name) =>
        name is { Length: > 0 and <= 64 } && name[0] != '-'
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-' or '_')
        && !name.Contains("..", StringComparison.Ordinal);
}
