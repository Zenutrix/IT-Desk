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
    IBrush Brush,
    IBrush Tint,
    ConnectionType? Type = null,
    bool IsFolder = false,
    bool IsAvailable = true)
{
    public bool IsComingSoon => !IsAvailable;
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

    public NewItemDialogViewModel(string? targetFolder)
    {
        TargetFolder = string.IsNullOrEmpty(targetFolder) ? "Oberste Ebene" : targetFolder.Replace("\\", "  ›  ");
        Categories =
        [
            new(All, Icons.Layers, AllKinds.Count),
            .. AllKinds.GroupBy(k => k.Category).Select(g => new NewItemCategory(g.Key, CategoryIcon(g.Key), g.Count())),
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
        foreach (var k in AllKinds)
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
        "Fernsteuerung" => Icons.Rdp,
        "Terminal" => Icons.Ssh,
        "Web" => Icons.Web,
        "Fernwartung" => Icons.RemoteSupport,
        "Organisation" => Icons.Folder,
        _ => Icons.Info,
    };

    private static IReadOnlyList<NewItemKind> BuildKinds()
    {
        static NewItemKind Session(ConnectionType t, string desc, string cat)
        {
            var c = IconCatalog.DefaultFor(t);
            return new(ConnectionTypeInfo.DisplayName(t) switch
            {
                "RDP" => "Remotedesktop (RDP)",
                "SSH" => "SSH-Terminal",
                "Web" => "Webseite",
                "VNC" => "VNC-Bildschirmfreigabe",
                var n => n,
            }, desc, cat, Icons.ForType(t), c.Brush, c.Tint, Type: t);
        }

        static NewItemKind Soon(string name, string desc, string cat, Geometry icon)
        {
            var c = IconCatalog.FindColor("slate")!;
            return new(name, desc, cat, icon, c.Brush, c.Tint, IsAvailable: false);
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
            Soon("SFTP", "Dateien über SSH übertragen", "Terminal", Icons.Storage),
            Soon("Telnet", "Ältere Netzwerkgeräte ohne SSH", "Terminal", Icons.Switch),
            Soon("PowerShell (WinRM)", "Windows-Fernverwaltung per PowerShell-Remoting", "Terminal", Icons.Code),
        ];
    }
}
