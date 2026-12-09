using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using ITDesk.App.Controls;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

/// <summary>Eine Art von Eintrag, die angelegt werden kann (Sitzungstyp oder Ordner).</summary>
public sealed record NewItemKind(
    string Name,
    string Description,
    string Category,
    Geometry Icon,
    IBrush? Brush,
    IBrush Tint,
    ConnectionType? Type = null,
    bool IsFolder = false,
    bool IsAvailable = true,
    string? PluginId = null)
{
    public bool IsComingSoon => !IsAvailable;
    /// <summary>Herstellerlogo statt Symbol (TeamViewer, AnyDesk …).</summary>
    public IImage? Logo => Type is { } t ? VendorLogo.ForType(t) : null;
    public bool HasLogo => Logo is not null;
    public double ItemOpacity => IsAvailable ? 1.0 : 0.5;
}

public sealed record NewItemCategory(string Name, Geometry Icon, int Count)
{
    public string CountText => Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Auswahl „Neuer Eintrag“: Kategorien links, Suche oben, Kacheln mit Beschreibung.</summary>
public sealed partial class NewItemDialogViewModel : DialogViewModel
{
    private const string All = "Alle";

    private static readonly IReadOnlyList<NewItemKind> AllKinds = BuildKinds();

    private readonly IReadOnlyList<NewItemKind> _kinds;

    /// <param name="plugins">Aktivierte Plugins – erscheinen als eigene Sitzungstypen.</param>
    public NewItemDialogViewModel(string? targetFolder, IEnumerable<ITDesk.Protocols.Remote.Plugins.PluginManifest>? plugins = null)
    {
        var tint = IconCatalog.EntryDefault.Tint;
        _kinds = [.. AllKinds, .. (plugins ?? []).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).Select(p =>
            new NewItemKind(p.Name, $"{p.Description} (Plugin von {p.Author})".Trim(), p.Category, Icons.PuzzlePiece, null, tint, ConnectionType.Plugin, PluginId: p.Id))];
        TargetFolder = string.IsNullOrEmpty(targetFolder) ? "Oberste Ebene" : targetFolder.Replace("\\", "  ›  ");
        Categories =
        [
            new(All, Icons.Layers, _kinds.Count),
            .. _kinds.GroupBy(k => k.Category).Select(g => new NewItemCategory(g.Key, CategoryIcon(g.Key), g.Count())),
        ];
        SelectedCategory = Categories[0];
        Refresh();
    }

    public override string Title => "Neuer Eintrag";
    public override string ConfirmText => "Anlegen";
    public override Thickness ContentPadding => new(0);

    /// <summary>Ordner, in dem der Eintrag angelegt wird.</summary>
    public string TargetFolder { get; }

    public IReadOnlyList<NewItemCategory> Categories { get; }
    public ObservableCollection<NewItemKind> Items { get; } = [];
    public bool HasNoResults => Items.Count == 0;

    [ObservableProperty]
    public partial NewItemCategory? SelectedCategory { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial NewItemKind? SelectedItem { get; set; }

    partial void OnSelectedCategoryChanged(NewItemCategory? value) => Refresh();
    partial void OnSearchTextChanged(string value) => Refresh();

    private void Refresh()
    {
        var q = SearchText.Trim();
        var cat = SelectedCategory?.Name ?? All;
        var keep = SelectedItem;
        Items.Clear();
        foreach (var k in _kinds)
        {
            if (cat != All && k.Category != cat) continue;
            if (q.Length > 0 && !k.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !k.Description.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            Items.Add(k);
        }
        SelectedItem = keep is not null && Items.Contains(keep) ? keep : Items.FirstOrDefault(i => i.IsAvailable);
        OnPropertyChanged(nameof(HasNoResults));
    }

    protected override Task<bool> ValidateAsync()
    {
        if (SelectedItem is null) { Error = "Bitte eine Art auswählen."; return Task.FromResult(false); }
        if (!SelectedItem.IsAvailable) { Error = $"{SelectedItem.Name} folgt in einer späteren Version."; return Task.FromResult(false); }
        return Task.FromResult(true);
    }

    private static Geometry CategoryIcon(string category) => category switch
    {
        "Fernsteuerung" => Icons.Desktop,
        "Terminal" => Icons.Terminal,
        "Web" => Icons.Web,
        "Fernwartung" => Icons.RemoteSupport,
        "Dateien" => Icons.Ftp,
        "Infrastruktur" => Icons.Bmc,
        "Cloud & Container" => Icons.CloudShell,
        "Wissen" => Icons.Document,
        "Organisation" => Icons.Folder,
        "Plugins" => Icons.PuzzlePiece,
        _ => Icons.Info,
    };

    private static IReadOnlyList<NewItemKind> BuildKinds()
    {
        static NewItemKind Session(ConnectionType t, string desc, string cat)
        {
            var c = IconCatalog.EntryDefault;
            return new(ConnectionTypeInfo.DisplayName(t) switch
            {
                "RDP" => "Remotedesktop (RDP)",
                "SSH" => "SSH-Terminal",
                "Web" => "Webseite",
                "VNC" => "VNC-Bildschirmfreigabe",
                "PowerShell" => "PowerShell (WinRM)",
                "Seriell" => "Serielle Konsole",
                "FTP" => "FTP / FTPS",
                "Freigabe (SMB)" => "Windows-Freigabe (SMB)",
                var n => n,
            }, desc, cat, Icons.ForType(t), null, c.Tint, Type: t);
        }

        var folder = IconCatalog.FolderDefault;
        return
        [
            Session(ConnectionType.Rdp, "Windows-Server und Arbeitsplätze per Remotedesktop", "Fernsteuerung"),
            Session(ConnectionType.Ssh, "Linux, Switches, Firewalls – eingebettetes Terminal im Tab", "Terminal"),
            Session(ConnectionType.Web, "Weboberflächen von Firewalls, NAS, Routern oder Portalen", "Web"),
            new("Ordner", "Sitzungen nach Kunde, Standort oder Gerätetyp gliedern", "Organisation",
                Icons.FolderClosed, folder.Brush, folder.Tint, IsFolder: true),
            Session(ConnectionType.Vnc, "Bildschirmfreigabe für Linux, macOS und Embedded-Geräte – über den installierten Viewer", "Fernsteuerung"),
            Session(ConnectionType.TeamViewer, "Fernwartung über die TeamViewer-ID – Passwort wird bereitgelegt", "Fernwartung"),
            Session(ConnectionType.AnyDesk, "Fernwartung über AnyDesk-ID oder Alias – Passwort wird automatisch übergeben", "Fernwartung"),
            Session(ConnectionType.Credential, "Benutzername, Passwort und Einmalcode ohne Verbindung – z. B. Portale, WLAN, Lizenzen", "Organisation"),
            Session(ConnectionType.Document, "Notiz bzw. Dokumentation in Markdown, verschlüsselt in der Datei", "Wissen"),
            Session(ConnectionType.Certificate, "TLS-Zertifikat mit Ablaufdatum, Namen und Fingerabdruck – PEM einfügen", "Organisation"),
            Session(ConnectionType.Telnet, "Ältere Netzwerkgeräte und Konsolenserver ohne SSH – unverschlüsselt", "Terminal"),
            Session(ConnectionType.Serial, "Konsolenkabel (COM/USB) mit Baudrate, Parität und Flusssteuerung pro Sitzung", "Terminal"),
            Session(ConnectionType.PowerShell, "Windows-Fernverwaltung per PowerShell-Remoting (Enter-PSSession)", "Terminal"),
            Session(ConnectionType.Mosh, "Mobile Shell für wackelige Verbindungen – über den installierten mosh-Client", "Terminal"),
            Session(ConnectionType.Ftp, "Dateibrowser für FTP und FTPS (TLS) – Dateien über SSH: Kontextmenü einer SSH-Sitzung", "Dateien"),
            Session(ConnectionType.Smb, "Windows-Freigabe mit gespeicherten Zugangsdaten im Explorer öffnen", "Dateien"),
            Session(ConnectionType.VmConsole, "Proxmox- oder ESXi-Konsole im Tab, Hyper-V über vmconnect", "Infrastruktur"),
            Session(ConnectionType.WinBox, "MikroTik-Router über WinBox – per IP, Name oder MAC-Adresse, mit automatischer Anmeldung", "Infrastruktur"),
            Session(ConnectionType.Ipmi, "iDRAC, iLO, IPMI: Weboberfläche im Tab, optional Seriell über LAN (SOL)", "Infrastruktur"),
            Session(ConnectionType.Database, "SQL Server, PostgreSQL, MySQL – mit SSMS, sqlcmd, psql oder DBeaver", "Infrastruktur"),
            Session(ConnectionType.RustDesk, "Fernwartung über die RustDesk-ID – Passwort wird bereitgelegt", "Fernwartung"),
            Session(ConnectionType.Splashtop, "Fernwartung über den installierten Splashtop-Client", "Fernwartung"),
            Session(ConnectionType.ChromeRemoteDesktop, "Chrome Remote Desktop im Browser öffnen", "Fernwartung"),
            Session(ConnectionType.X2Go, "Linux-Desktops über X2Go (SSH-basiert)", "Fernsteuerung"),
            Session(ConnectionType.NoMachine, "Linux-, macOS- und Windows-Desktops über NoMachine (NX)", "Fernsteuerung"),
            Session(ConnectionType.Citrix, "Veröffentlichte Desktops und Anwendungen über die Citrix Workspace-App", "Fernsteuerung"),
            Session(ConnectionType.Container, "Shell in einem Docker-Container oder Kubernetes-Pod (docker/kubectl exec)", "Cloud & Container"),
            Session(ConnectionType.CloudShell, "Azure Bastion oder AWS Systems Manager – Zugang ohne offene Ports", "Cloud & Container"),
        ];
    }
}
