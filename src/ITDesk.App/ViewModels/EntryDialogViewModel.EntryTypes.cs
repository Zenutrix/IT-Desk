using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using ITDesk.App.Controls;
using ITDesk.Core;
using ITDesk.Protocols.Console;
using ITDesk.Protocols.Remote;
using ITDesk.Protocols.Remote.Plugins;

namespace ITDesk.App.ViewModels;

/// <summary>Auswahl in einer Liste: gespeicherter Wert und Anzeige.</summary>
public sealed record ValueOption(string Value, string Display)
{
    public override string ToString() => Display;
}

/// <summary>
/// Sitzungseditor: Felder der weiteren Eintragstypen (Abschnitt „Optionen“) – gespeichert in <see cref="Entry.Options"/>.
/// Eigene Datei, damit DialogViewModels.cs nur kleine Anknüpfungspunkte braucht.
/// </summary>
public sealed partial class EntryDialogViewModel
{
    private static readonly EditorSection SectionOptions = new("options", "Optionen", Icons.Layers);

    // ---- Sichtbarkeit je Typ ----

    public bool ShowHost => PluginHas(PluginFieldKind.Host) ?? ConnectionTypeInfo.UsesHost(Type);
    public bool ShowUrl => ConnectionTypeInfo.UsesUrl(Type);
    public bool ShowDomain => PluginHas(PluginFieldKind.Domain) ?? ConnectionTypeInfo.HasDomain(Type);
    public string UrlLabel => Type == ConnectionType.Web ? "URL *" : "URL";
    public bool ShowOptions => SelectedSection?.Key == "options";
    public bool HasOptionsSection => Type is not (ConnectionType.Document or ConnectionType.Credential or ConnectionType.Certificate);
    public bool IsCertificate => Type == ConnectionType.Certificate;

    public bool IsTelnet => Type == ConnectionType.Telnet;
    public bool IsSerial => Type == ConnectionType.Serial;
    public bool IsPowerShell => Type == ConnectionType.PowerShell;
    public bool IsFtp => Type == ConnectionType.Ftp;
    public bool IsVmConsole => Type == ConnectionType.VmConsole;
    public bool IsDatabase => Type == ConnectionType.Database;
    public bool IsSmb => Type == ConnectionType.Smb;
    public bool IsCitrix => Type == ConnectionType.Citrix;
    public bool IsX2Go => Type == ConnectionType.X2Go;
    public bool IsContainer => Type == ConnectionType.Container;
    public bool IsCloudShell => Type == ConnectionType.CloudShell;
    public bool ShowWebExternal => Type is ConnectionType.Web or ConnectionType.VmConsole or ConnectionType.Ipmi;
    /// <summary>WinBox im Tab gibt es nur unter Windows; dort lässt es sich auf „eigenes Fenster“ umstellen.</summary>
    public bool ShowWinBoxExternal => Type == ConnectionType.WinBox && OperatingSystem.IsWindows();
    public bool ShowLaunchExternal => EntryOptions.SupportsLaunchExternal(Type);
    public bool ShowVpn => HasOptionsSection;

    /// <summary>Das Host-Feld ist eine Netzwerkadresse (sonst Schnittstelle, Container oder Cloud-Ressource – eigene Prüfung).</summary>
    private bool HostIsAddress => Type is not (ConnectionType.Serial or ConnectionType.Container or ConnectionType.CloudShell);

    private string? HostLabelExtended => Type switch
    {
        ConnectionType.Serial => "Schnittstelle *",
        ConnectionType.Ipmi => "Host (für SOL)",
        ConnectionType.VmConsole => "Host / Hypervisor",
        ConnectionType.Splashtop => "Computername",
        ConnectionType.RustDesk => "RustDesk-ID *",
        ConnectionType.Container => "Container / Pod *",
        ConnectionType.CloudShell => "Ziel-VM / Instanz *",
        ConnectionType.Citrix => "StoreFront / Server *",
        ConnectionType.WinBox => "Adresse oder MAC *",
        ConnectionType.Plugin => PluginField(PluginFieldKind.Host) is { } f ? f.Label + (f.Required ? " *" : "") : null,
        _ => null,
    };

    private string? HostPlaceholderExtended => Type switch
    {
        ConnectionType.Serial => OperatingSystem.IsWindows() ? "z. B. COM3" : "z. B. /dev/ttyUSB0",
        ConnectionType.RustDesk => "z. B. 123 456 789",
        ConnectionType.CloudShell => "Azure: Ressourcen-ID der VM · AWS: i-0123456789abcdef0",
        ConnectionType.Container => "z. B. web-1 bzw. api-7d9f8-abcde",
        ConnectionType.Splashtop => "Name des Computers in Splashtop",
        ConnectionType.WinBox => "z. B. 192.168.88.1 oder D4:CA:6D:01:02:03",
        ConnectionType.Plugin => PluginField(PluginFieldKind.Host)?.Hint,
        _ => null,
    };

    private string? NewTitle => Type switch
    {
        ConnectionType.Credential => IsNew ? "Neue Zugangsdaten" : "Zugangsdaten bearbeiten",
        ConnectionType.Document => IsNew ? "Neues Dokument" : "Dokument bearbeiten",
        ConnectionType.Certificate => IsNew ? "Neues Zertifikat" : "Zertifikat bearbeiten",
        ConnectionType.Database => IsNew ? "Neue Datenbank-Verbindung" : "Datenbank-Verbindung bearbeiten",
        ConnectionType.Smb => IsNew ? "Neue Freigabe" : "Freigabe bearbeiten",
        ConnectionType.Plugin => IsNew ? $"Neue Sitzung: {PluginName}" : $"Sitzung bearbeiten: {PluginName}",
        _ => null,
    };

    // ---- Felder ----

    [ObservableProperty] public partial bool WebExternal { get; set; }
    [ObservableProperty] public partial bool WinBoxExternal { get; set; }
    [ObservableProperty] public partial bool LaunchExternal { get; set; }
    /// <summary>SSH-Agent weiterreichen (nur im externen Terminal möglich).</summary>
    [ObservableProperty] public partial bool SshAgentForwarding { get; set; }
    public bool ShowSshAgentForwarding => Type == ConnectionType.Ssh;
    [ObservableProperty] public partial ValueOption VpnKind { get; set; } = VpnKinds[0];
    [ObservableProperty] public partial string VpnProfile { get; set; } = "";
    [ObservableProperty] public partial string WolMac { get; set; } = "";
    [ObservableProperty] public partial string WolBroadcast { get; set; } = "";
    [ObservableProperty] public partial bool WolBefore { get; set; }

    [ObservableProperty] public partial bool TelnetAutoLogin { get; set; }

    [ObservableProperty] public partial int SerialBaud { get; set; } = 9600;
    [ObservableProperty] public partial ValueOption SerialDataBits { get; set; } = DataBitOptions[3];
    [ObservableProperty] public partial ValueOption SerialParity { get; set; } = ParityOptions[0];
    [ObservableProperty] public partial ValueOption SerialStopBits { get; set; } = StopBitOptions[0];
    [ObservableProperty] public partial ValueOption SerialFlow { get; set; } = FlowOptions[0];
    [ObservableProperty] public partial ValueOption SerialNewline { get; set; } = NewlineOptions[0];
    [ObservableProperty] public partial bool SerialLocalEcho { get; set; }
    public IReadOnlyList<string> SerialPorts { get; private set; } = [];

    [ObservableProperty] public partial bool PsUseSsl { get; set; }
    [ObservableProperty] public partial ValueOption FtpSecurity { get; set; } = FtpOptions[1];

    [ObservableProperty] public partial ValueOption VmPlatform { get; set; } = VmPlatforms[0];
    [ObservableProperty] public partial string VmName { get; set; } = "";
    [ObservableProperty] public partial string VmNode { get; set; } = "";

    [ObservableProperty] public partial ValueOption DbEngine { get; set; } = DbEngines[0];
    [ObservableProperty] public partial ValueOption DbClient { get; set; } = DbClients[0];
    [ObservableProperty] public partial string DbName { get; set; } = "";

    [ObservableProperty] public partial string SmbShare { get; set; } = "";
    [ObservableProperty] public partial string CitrixApp { get; set; } = "";
    [ObservableProperty] public partial string X2GoCommand { get; set; } = "";

    [ObservableProperty] public partial ValueOption ContainerRuntime { get; set; } = ContainerRuntimes[0];
    [ObservableProperty] public partial string ContainerContext { get; set; } = "";
    [ObservableProperty] public partial string ContainerNamespace { get; set; } = "";
    [ObservableProperty] public partial string ContainerName { get; set; } = "";
    [ObservableProperty] public partial string ContainerShell { get; set; } = "";

    [ObservableProperty] public partial ValueOption CloudProvider { get; set; } = CloudProviders[0];
    [ObservableProperty] public partial string CloudBastion { get; set; } = "";
    [ObservableProperty] public partial string CloudResourceGroup { get; set; } = "";
    [ObservableProperty] public partial string CloudProfile { get; set; } = "";
    [ObservableProperty] public partial string CloudRegion { get; set; } = "";

    public bool IsAzure => CloudProvider.Value == "azure";
    public bool IsAws => !IsAzure;
    public bool IsProxmox => VmPlatform.Value == "proxmox";
    public bool IsHyperV => VmPlatform.Value == "hyperv";
    public bool IsKubernetes => ContainerRuntime.Value == "kubectl";
    public bool HasVpn => VpnKind.Value.Length > 0;

    partial void OnCloudProviderChanged(ValueOption value) { OnPropertyChanged(nameof(IsAzure)); OnPropertyChanged(nameof(IsAws)); }
    partial void OnVmPlatformChanged(ValueOption value) { OnPropertyChanged(nameof(IsProxmox)); OnPropertyChanged(nameof(IsHyperV)); }
    partial void OnContainerRuntimeChanged(ValueOption value) => OnPropertyChanged(nameof(IsKubernetes));
    partial void OnVpnKindChanged(ValueOption value) => OnPropertyChanged(nameof(HasVpn));
    partial void OnTelnetAutoLoginChanged(bool value) => _plaintextConfirmed = false;
    partial void OnFtpSecurityChanged(ValueOption value) => _plaintextConfirmed = false;

    // ---- Auswahllisten ----

    public static readonly IReadOnlyList<ValueOption> VpnKinds =
        [new("", "Kein VPN"), new("rasdial", "Windows-VPN (rasdial)"), new("wireguard", "WireGuard"), new("openvpn", "OpenVPN")];
    public static readonly IReadOnlyList<ValueOption> DataBitOptions = [new("5", "5"), new("6", "6"), new("7", "7"), new("8", "8")];
    public static readonly IReadOnlyList<ValueOption> ParityOptions =
        [new("none", "Keine"), new("even", "Gerade (Even)"), new("odd", "Ungerade (Odd)"), new("mark", "Mark"), new("space", "Space")];
    public static readonly IReadOnlyList<ValueOption> StopBitOptions = [new("one", "1"), new("onepointfive", "1,5"), new("two", "2")];
    public static readonly IReadOnlyList<ValueOption> FlowOptions =
        [new("none", "Keine"), new("rtscts", "Hardware (RTS/CTS)"), new("xonxoff", "Software (XON/XOFF)")];
    public static readonly IReadOnlyList<ValueOption> NewlineOptions = [new("cr", "CR (Enter)"), new("crlf", "CR LF"), new("lf", "LF")];
    public static readonly IReadOnlyList<ValueOption> FtpOptions =
        [new("plain", "Unverschlüsselt (FTP)"), new("explicit", "Explizites TLS (FTPS, AUTH TLS)"), new("implicit", "Implizites TLS (FTPS, Port 990)")];
    public static readonly IReadOnlyList<ValueOption> VmPlatforms =
        [new("proxmox", "Proxmox VE (noVNC)"), new("esxi", "VMware ESXi"), new("hyperv", "Hyper-V (vmconnect)")];
    public static readonly IReadOnlyList<ValueOption> DbEngines =
        [new("sqlserver", "SQL Server"), new("postgresql", "PostgreSQL"), new("mysql", "MySQL / MariaDB")];
    public static readonly IReadOnlyList<ValueOption> DbClients =
        [new("", "Automatisch"), new("ssms", "SQL Server Management Studio"), new("sqlcmd", "sqlcmd (Terminal)"), new("psql", "psql (Terminal)"),
         new("pgadmin", "pgAdmin"), new("mysql", "mysql (Terminal)"), new("dbeaver", "DBeaver")];
    public static readonly IReadOnlyList<ValueOption> ContainerRuntimes = [new("docker", "Docker"), new("kubectl", "Kubernetes (kubectl)")];
    public static readonly IReadOnlyList<ValueOption> CloudProviders = [new("azure", "Azure Bastion"), new("aws", "AWS Systems Manager (SSM)")];

    public IReadOnlyList<ValueOption> VpnKindOptions => VpnKinds;
    public IReadOnlyList<ValueOption> SerialDataBitOptions => DataBitOptions;
    public IReadOnlyList<ValueOption> SerialParityOptions => ParityOptions;
    public IReadOnlyList<ValueOption> SerialStopBitOptions => StopBitOptions;
    public IReadOnlyList<ValueOption> SerialFlowOptions => FlowOptions;
    public IReadOnlyList<ValueOption> SerialNewlineOptions => NewlineOptions;
    /// <summary>Übliche Baudraten (plus eine abweichende, bereits gespeicherte).</summary>
    public IReadOnlyList<int> SerialBaudRates { get; private set; } = SerialSettings.CommonBaudRates;
    public IReadOnlyList<ValueOption> FtpSecurityOptions => FtpOptions;
    public IReadOnlyList<ValueOption> VmPlatformOptions => VmPlatforms;
    public IReadOnlyList<ValueOption> DbEngineOptions => DbEngines;
    public IReadOnlyList<ValueOption> DbClientOptions => DbClients;
    public IReadOnlyList<ValueOption> ContainerRuntimeOptions => ContainerRuntimes;
    public IReadOnlyList<ValueOption> CloudProviderOptions => CloudProviders;

    private static ValueOption Pick(IReadOnlyList<ValueOption> list, string? value) =>
        list.FirstOrDefault(o => string.Equals(o.Value, value, StringComparison.OrdinalIgnoreCase)) ?? list[0];

    private bool _plaintextConfirmed;

    /// <summary>Optionen aus dem Eintrag übernehmen (im Konstruktor).</summary>
    private void LoadEntryTypeOptions(Entry e)
    {
        WebExternal = e.GetBool(EntryOptions.WebExternal);
        WinBoxExternal = e.GetBool(EntryOptions.WinBoxExternal);
        LaunchExternal = e.GetBool(EntryOptions.LaunchExternal);
        SshAgentForwarding = e.GetBool(EntryOptions.SshAgentForwarding);
        VpnKind = Pick(VpnKinds, e.Get(EntryOptions.VpnKind));
        VpnProfile = e.Get(EntryOptions.VpnProfile) ?? "";
        WolMac = e.Get(EntryOptions.WolMac) ?? "";
        WolBroadcast = e.Get(EntryOptions.WolBroadcast) ?? "";
        WolBefore = e.GetBool(EntryOptions.WolBefore);
        TelnetAutoLogin = e.GetBool(EntryOptions.TelnetAutoLogin);

        var serial = SerialSettings.From(e);
        if (!SerialSettings.CommonBaudRates.Contains(serial.BaudRate))
            SerialBaudRates = [.. SerialSettings.CommonBaudRates.Append(serial.BaudRate).Order()];
        SerialBaud = serial.BaudRate;
        SerialDataBits = Pick(DataBitOptions, serial.DataBits.ToString(CultureInfo.InvariantCulture));
        SerialParity = Pick(ParityOptions, serial.Parity.ToString());
        SerialStopBits = Pick(StopBitOptions, serial.StopBits.ToString());
        SerialFlow = Pick(FlowOptions, serial.Flow.ToString());
        SerialNewline = Pick(NewlineOptions, serial.Newline.ToString());
        SerialLocalEcho = serial.LocalEcho;
        if (e.Type == ConnectionType.Serial) RefreshSerialPorts();

        PsUseSsl = e.GetBool(EntryOptions.PsUseSsl);
        FtpSecurity = Pick(FtpOptions, e.Get(EntryOptions.FtpSecurity) ?? "explicit");
        VmPlatform = Pick(VmPlatforms, e.Get(EntryOptions.VmPlatform));
        VmName = e.Get(EntryOptions.VmName) ?? "";
        VmNode = e.Get(EntryOptions.VmNode) ?? "";
        DbEngine = Pick(DbEngines, e.Get(EntryOptions.DbEngine));
        DbClient = Pick(DbClients, e.Get(EntryOptions.DbClient));
        DbName = e.Get(EntryOptions.DbName) ?? "";
        SmbShare = e.Get(EntryOptions.SmbShare) ?? "";
        CitrixApp = e.Get(EntryOptions.CitrixApp) ?? "";
        X2GoCommand = e.Get(EntryOptions.X2GoCommand) ?? "";
        ContainerRuntime = Pick(ContainerRuntimes, e.Get(EntryOptions.ContainerRuntime));
        ContainerContext = e.Get(EntryOptions.ContainerContext) ?? "";
        ContainerNamespace = e.Get(EntryOptions.ContainerNamespace) ?? "";
        ContainerName = e.Get(EntryOptions.ContainerName) ?? "";
        ContainerShell = e.Get(EntryOptions.ContainerShell) ?? "";
        CloudProvider = Pick(CloudProviders, e.Get(EntryOptions.CloudProvider));
        CloudBastion = e.Get(EntryOptions.CloudBastion) ?? "";
        CloudResourceGroup = e.Get(EntryOptions.CloudResourceGroup) ?? "";
        CloudProfile = e.Get(EntryOptions.CloudProfile) ?? "";
        CloudRegion = e.Get(EntryOptions.CloudRegion) ?? "";
        _plaintextConfirmed = false;
    }

    private void RefreshSerialPorts()
    {
        try { SerialPorts = SerialConnection.AvailablePorts(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { SerialPorts = []; }
        OnPropertyChanged(nameof(SerialPorts));
    }

    /// <summary>Nach einem Typwechsel: abhängige Anzeigen aktualisieren.</summary>
    private void OnEntryTypeChanged()
    {
        foreach (var name in (string[])[nameof(ShowHost), nameof(ShowUrl), nameof(ShowDomain), nameof(UrlLabel), nameof(HasOptionsSection), nameof(IsTelnet), nameof(IsSerial),
                     nameof(IsPowerShell), nameof(IsFtp), nameof(IsVmConsole), nameof(IsDatabase), nameof(IsSmb), nameof(IsCitrix), nameof(IsX2Go),
                     nameof(IsContainer), nameof(IsCloudShell), nameof(ShowWebExternal), nameof(ShowWinBoxExternal), nameof(ShowLaunchExternal), nameof(ShowSshAgentForwarding), nameof(ShowVpn), nameof(IsCertificate)])
            OnPropertyChanged(name);
        if (Type == ConnectionType.Serial && SerialPorts.Count == 0) RefreshSerialPorts();
        _plaintextConfirmed = false;
    }

    /// <summary>Prüft die Felder der weiteren Typen; null = in Ordnung. Setzt bei Bedarf den Abschnitt.</summary>
    private string? ValidateEntryTypeOptions(bool hasPassword)
    {
        if (ValidatePlugin(hasPassword) is { } pluginError)
        {
            GoTo("general");
            return pluginError;
        }
        string? Fail(string section, string message)
        {
            GoTo(section);
            return message;
        }

        if (Type == ConnectionType.Serial)
        {
            if (!SerialSettings.IsValidPortName(Host.Trim())) return Fail("general", "Bitte eine gültige Schnittstelle angeben (z. B. COM3 bzw. /dev/ttyUSB0).");
        }
        if (Type == ConnectionType.Ipmi && Host.Trim().Length == 0 && Url.Trim().Length == 0)
            return Fail("general", "Bitte die Adresse des Management-Controllers (URL oder Host) angeben.");
        if (Type == ConnectionType.VmConsole && VmPlatform.Value == "hyperv" && !ArgGuard.IsSafeName(NullIfEmptyText(VmName), 100))
            return Fail("options", "Bitte den Namen der Hyper-V-VM angeben.");
        if (Type == ConnectionType.VmConsole && VmPlatform.Value != "hyperv" && Host.Trim().Length == 0 && Url.Trim().Length == 0)
            return Fail("general", "Bitte Host oder URL der Konsole angeben.");
        if (Type == ConnectionType.Container)
        {
            if (!ArgGuard.IsSafeIdentifier(NullIfEmptyText(Host))) return Fail("general", "Bitte den Container bzw. Pod angeben (Buchstaben, Ziffern, . _ -).");
            foreach (var v in (string[])[ContainerContext, ContainerNamespace, ContainerName])
                if (v.Trim().Length > 0 && !ArgGuard.IsSafeIdentifier(v.Trim())) return Fail("options", $"Ungültige Angabe: „{v.Trim()}“.");
            if (ContainerShell.Trim().Length > 0 && !ArgGuard.IsSafeShell(ContainerShell.Trim())) return Fail("options", "Ungültige Shell (z. B. /bin/sh oder /bin/bash).");
        }
        if (Type == ConnectionType.CloudShell && !ArgGuard.IsSafeIdentifier(NullIfEmptyText(Host), 1000))
            return Fail("general", CloudProvider.Value == "azure" ? "Bitte die Ressourcen-ID der Ziel-VM angeben." : "Bitte die Instanz-ID angeben (z. B. i-0123456789abcdef0).");
        if (Type == ConnectionType.CloudShell && CloudProvider.Value == "azure"
            && (!ArgGuard.IsSafeIdentifier(NullIfEmptyText(CloudBastion)) || !ArgGuard.IsSafeIdentifier(NullIfEmptyText(CloudResourceGroup))))
            return Fail("options", "Bitte Bastion-Name und Ressourcengruppe angeben.");
        if (ShowVpn && WolMac.Trim().Length > 0 && WakeOnLan.ParseMac(WolMac) is null)
            return Fail("options", "Ungültige MAC-Adresse für Wake-on-LAN (z. B. AA:BB:CC:DD:EE:FF).");
        if (ShowVpn && WolMac.Trim().Length > 0 && WakeOnLan.ParseBroadcast(WolBroadcast) is null)
            return Fail("options", "Ungültige Broadcast-Adresse (IPv4, z. B. 192.168.1.255).");
        if (VpnKind.Value.Length > 0 && (!ArgGuard.IsSafeName(NullIfEmptyText(VpnProfile), 260) || VpnProfile.Contains('"')))
            return Fail("options", "Bitte das VPN-Profil (Name bzw. Konfigurationsdatei) angeben.");

        // Klartext-Passwort: beim ersten Speichern warnen, beim zweiten übernehmen.
        var plaintext = hasPassword && ((Type == ConnectionType.Telnet && TelnetAutoLogin) || (Type == ConnectionType.Ftp && FtpSecurity.Value == "plain"));
        if (plaintext && !_plaintextConfirmed)
        {
            _plaintextConfirmed = true;
            return Fail(Type == ConnectionType.Telnet ? "options" : "general",
                $"Achtung: {(Type == ConnectionType.Telnet ? "Telnet" : "FTP")} überträgt das Passwort unverschlüsselt – jeder im Netz kann es mitlesen. " +
                "Zum Bestätigen erneut speichern.");
        }
        return null;
    }

    private static string? NullIfEmptyText(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Optionen des aktuellen Typs in den Eintrag schreiben; fremde/unbekannte Schlüssel bleiben erhalten.</summary>
    private void ApplyEntryTypeOptions()
    {
        var e = Entry;
        var t = Type;
        void Put(string key, string? value, bool when) => e.Set(key, when ? NullIfEmptyText(value) : null);
        void Flag(string key, bool value, bool when) => e.SetBool(key, when && value);
        ApplyPlugin();

        Flag(EntryOptions.WebExternal, WebExternal, ShowWebExternal);
        // Nur unter Windows wählbar; anderswo den gespeicherten Wert behalten.
        if (ShowWinBoxExternal) Flag(EntryOptions.WinBoxExternal, WinBoxExternal, true);
        Flag(EntryOptions.LaunchExternal, LaunchExternal, ShowLaunchExternal);
        Flag(EntryOptions.SshAgentForwarding, SshAgentForwarding, ShowSshAgentForwarding);
        Put(EntryOptions.VpnKind, VpnKind.Value, ShowVpn);
        Put(EntryOptions.VpnProfile, VpnProfile, ShowVpn && VpnKind.Value.Length > 0);
        var mac = WakeOnLan.ParseMac(WolMac);
        Put(EntryOptions.WolMac, mac is null ? null : WakeOnLan.FormatMac(mac), ShowVpn);
        Put(EntryOptions.WolBroadcast, WolBroadcast, ShowVpn && mac is not null);
        Flag(EntryOptions.WolBefore, WolBefore, ShowVpn && mac is not null);
        Flag(EntryOptions.TelnetAutoLogin, TelnetAutoLogin, t == ConnectionType.Telnet);

        // Seriell: nur abweichende Werte speichern.
        foreach (var key in (string[])[EntryOptions.SerialBaud, EntryOptions.SerialDataBits, EntryOptions.SerialParity, EntryOptions.SerialStopBits,
                     EntryOptions.SerialFlow, EntryOptions.SerialNewline, EntryOptions.SerialLocalEcho])
            e.Set(key, null);
        if (t == ConnectionType.Serial)
        {
            var settings = new SerialSettings(
                SerialBaud is > 0 and <= 4_000_000 ? SerialBaud : 9600,
                int.Parse(SerialDataBits.Value, CultureInfo.InvariantCulture),
                Enum.Parse<SerialParity>(SerialParity.Value, true),
                Enum.Parse<SerialStopBits>(SerialStopBits.Value, true),
                Enum.Parse<SerialFlowControl>(SerialFlow.Value, true),
                Enum.Parse<SerialNewline>(SerialNewline.Value, true),
                SerialLocalEcho);
            settings.ApplyTo(e);
        }

        Flag(EntryOptions.PsUseSsl, PsUseSsl, t == ConnectionType.PowerShell);
        Put(EntryOptions.FtpSecurity, FtpSecurity.Value, t == ConnectionType.Ftp);
        Put(EntryOptions.VmPlatform, VmPlatform.Value, t == ConnectionType.VmConsole);
        Put(EntryOptions.VmName, VmName, t == ConnectionType.VmConsole);
        Put(EntryOptions.VmNode, VmNode, t == ConnectionType.VmConsole && IsProxmox);
        Put(EntryOptions.DbEngine, DbEngine.Value, t == ConnectionType.Database);
        Put(EntryOptions.DbClient, DbClient.Value, t == ConnectionType.Database);
        Put(EntryOptions.DbName, DbName, t == ConnectionType.Database);
        Put(EntryOptions.SmbShare, SmbShare, t == ConnectionType.Smb);
        Put(EntryOptions.CitrixApp, CitrixApp, t == ConnectionType.Citrix);
        Put(EntryOptions.X2GoCommand, X2GoCommand, t == ConnectionType.X2Go);
        Put(EntryOptions.ContainerRuntime, ContainerRuntime.Value, t == ConnectionType.Container);
        Put(EntryOptions.ContainerContext, ContainerContext, t == ConnectionType.Container);
        Put(EntryOptions.ContainerNamespace, ContainerNamespace, t == ConnectionType.Container && IsKubernetes);
        Put(EntryOptions.ContainerName, ContainerName, t == ConnectionType.Container && IsKubernetes);
        Put(EntryOptions.ContainerShell, ContainerShell, t == ConnectionType.Container);
        Put(EntryOptions.CloudProvider, CloudProvider.Value, t == ConnectionType.CloudShell);
        Put(EntryOptions.CloudBastion, CloudBastion, t == ConnectionType.CloudShell && IsAzure);
        Put(EntryOptions.CloudResourceGroup, CloudResourceGroup, t == ConnectionType.CloudShell && IsAzure);
        Put(EntryOptions.CloudProfile, CloudProfile, t == ConnectionType.CloudShell && IsAws);
        Put(EntryOptions.CloudRegion, CloudRegion, t == ConnectionType.CloudShell && IsAws);
    }
}
