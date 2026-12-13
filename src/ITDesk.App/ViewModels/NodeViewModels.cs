using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using ITDesk.App.Controls;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

/// <summary>Knoten im Navigationsbaum (Ordner oder Sitzung).</summary>
public abstract partial class NodeViewModel : ViewModelBase
{
    protected NodeViewModel(FolderNodeViewModel? parent) => Parent = parent;

    public abstract Guid Id { get; }
    public abstract string Name { get; }
    public abstract Geometry Icon { get; }
    /// <summary>Symbolfarbe; null = Textfarbe des Themas.</summary>
    public abstract IBrush? IconBrush { get; }
    public abstract bool IsFolder { get; }
    public bool IsEntry => !IsFolder;

    /// <summary>Beim Ziehen im Baum: Ziel unter dem Mauszeiger wird hervorgehoben.</summary>
    [ObservableProperty] public partial bool IsDropTarget { get; set; }
    /// <summary>Beim Ziehen: Einfügelinie über bzw. unter der Zeile (Ablegen davor/dahinter).</summary>
    [ObservableProperty] public partial bool DropLineTop { get; set; }
    [ObservableProperty] public partial bool DropLineBottom { get; set; }
    /// <summary>Kurzes Aufleuchten, wenn die Sprungsuche diesen Knoten gefunden hat.</summary>
    [ObservableProperty] public partial bool IsFlashing { get; set; }
    /// <summary>Ordner mit eingeschränkten Berechtigungen (Schloss im Baum, nur für Administratoren sichtbar).</summary>
    [ObservableProperty] public partial bool IsRestricted { get; set; }
    /// <summary>Eigenes Bild (Favicon) oder Herstellerlogo statt Symbol.</summary>
    public virtual IImage? IconImage => null;
    public bool HasImage => IconImage is not null;
    public bool ShowEntryGlyph => IsEntry && !HasImage;
    public virtual bool HasCount => false;
    public virtual string CountText => "";
    public virtual bool ShowStar => false;
    public FolderNodeViewModel? Parent { get; }
    public ObservableCollection<NodeViewModel> Children { get; } = [];

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    /// <summary>Wird aufgerufen, wenn der Benutzer einen Ordner auf-/zuklappt (Zustand bleibt beim Neuaufbau erhalten).</summary>
    public Action<Guid, bool>? ExpandedChanged { get; init; }

    partial void OnIsExpandedChanged(bool value)
    {
        ExpandedChanged?.Invoke(Id, value);
        OnPropertyChanged(nameof(Icon));
    }

    /// <summary>Ordnerpfad, z. B. „Kunden\Beispiel GmbH“.</summary>
    public string ParentPath => Parent is null ? "" : (Parent.ParentPath.Length == 0 ? Parent.Name : $"{Parent.ParentPath}\\{Parent.Name}");
}

public sealed class FolderNodeViewModel(Folder folder, FolderNodeViewModel? parent) : NodeViewModel(parent)
{
    public Folder Folder { get; } = folder;
    public override Guid Id => Folder.Id;
    public override string Name => Folder.Name;
    private readonly Geometry? _custom = IconCatalog.FindIcon(folder.Icon);

    public override Geometry Icon => _custom ?? (IsExpanded && Children.Count > 0 ? Icons.FolderOpen : Icons.FolderClosed);
    public override IBrush? IconBrush => IconCatalog.ColorFor(Folder).Brush;
    public override bool IsFolder => true;

    /// <summary>Anzahl Sitzungen (inkl. Unterordner) als kleine Zahl neben dem Namen.</summary>
    public override string CountText => TotalEntries > 0 ? TotalEntries.ToString(CultureInfo.InvariantCulture) : "";
    public override bool HasCount => TotalEntries > 0;

    public int TotalEntries { get; set; }
    public int TotalFolders { get; set; }
    public string Summary => $"{TotalEntries} {(TotalEntries == 1 ? "Sitzung" : "Sitzungen")} · {TotalFolders} {(TotalFolders == 1 ? "Unterordner" : "Unterordner")}";
}

public sealed class EntryNodeViewModel(Entry entry, FolderNodeViewModel? parent) : NodeViewModel(parent)
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    public Entry Entry { get; } = entry;
    public override Guid Id => Entry.Id;
    public override string Name => Entry.Name;
    public override Geometry Icon => IconCatalog.FindIcon(Entry.Icon) ?? Icons.ForType(Entry.Type);
    public override IBrush? IconBrush => IconCatalog.BrushFor(Entry);
    /// <summary>Hintergrund der Symbolkachel in der Übersicht.</summary>
    public IBrush IconTint => IconCatalog.ColorFor(Entry).Tint;
    public override bool IsFolder => false;
    // Vorrang: eigenes Bild, dann ein selbst gewähltes Symbol, dann das Herstellerlogo des Typs.
    public override IImage? IconImage =>
        FaviconImage.Get(Entry.IconImage) ?? (string.IsNullOrEmpty(Entry.Icon) ? VendorLogo.ForEntry(Entry) : null);

    public string TypeName => ConnectionTypeInfo.DisplayName(Entry.Type);
    public bool IsWeb => Entry.Type == ConnectionType.Web;
    public bool HasHost => !IsWeb && !string.IsNullOrEmpty(Entry.Host);
    public bool HasPort => !IsWeb && Entry.Port is not null;
    public bool HasUrl => IsWeb && !string.IsNullOrEmpty(Entry.Url);
    public bool HasUsername => !string.IsNullOrEmpty(Entry.Username);
    public bool HasDomain => !string.IsNullOrEmpty(Entry.Domain);
    public bool HasPassword => Entry.HasPassword;
    public bool HasDescription => !string.IsNullOrEmpty(Entry.Description);
    public bool HasNotes => !string.IsNullOrEmpty(Entry.Notes);

    private CertificateInfo? _certificate;
    private string? _certificateSource;

    /// <summary>Zertifikat aus den Notizen (nur beim Typ „Zertifikat“).</summary>
    public CertificateInfo? Certificate
    {
        get
        {
            if (Entry.Type != ConnectionType.Certificate) return null;
            if (!ReferenceEquals(_certificateSource, Entry.Notes)) { _certificateSource = Entry.Notes; _certificate = CertificateInfo.TryParse(Entry.Notes); }
            return _certificate;
        }
    }

    public bool IsCertificate => Entry.Type == ConnectionType.Certificate;
    public bool HasCertificate => Certificate is not null;
    public string CertificateStatus => Certificate?.StatusText(DateTimeOffset.UtcNow) ?? "Kein lesbares Zertifikat in den Notizen (PEM-Format).";
    public bool CertificateWarning => Certificate is { } c && (c.IsExpired(DateTimeOffset.UtcNow) || c.ExpiresSoon(DateTimeOffset.UtcNow));
    public string CertificateNames => Certificate is { Names.Count: > 0 } c ? string.Join(", ", c.Names) : "–";
    public bool IsFavorite => Entry.IsFavorite;
    public override bool ShowStar => Entry.IsFavorite;

    public string? Host => Entry.Host;
    public string? PortText => Entry.Port?.ToString(CultureInfo.InvariantCulture);
    public string? Url => Entry.Url;
    public string? Username => Entry.Username;
    public string? Domain => Entry.Domain;
    public string? Description => Entry.Description;
    public string? Notes => Entry.Notes;

    /// <summary>Unterzeile im Kopf: „Ordner\Pfad • Ziel“.</summary>
    public string Subtitle
    {
        get
        {
            var path = ParentPath;
            var target = Entry.Target;
            return string.IsNullOrEmpty(path) ? target ?? TypeName
                : string.IsNullOrEmpty(target) ? path : $"{path}  •  {target}";
        }
    }

    public string HistoryText
    {
        get
        {
            var created = $"Erstellt am {Entry.CreatedAt.ToLocalTime().ToString("g", De)}" + (Entry.CreatedBy is { } c ? $" von {c}" : "");
            if (Entry.Version <= 1) return created;
            return created + $"  ·  geändert am {Entry.UpdatedAt.ToLocalTime().ToString("g", De)}" + (Entry.UpdatedBy is { } u ? $" von {u}" : "");
        }
    }

    public bool Matches(string filter) =>
        Contains(Entry.Name, filter) || Contains(Entry.Host, filter) || Contains(Entry.Url, filter) ||
        Contains(Entry.Username, filter) || Contains(Entry.Description, filter) || Contains(Entry.Domain, filter);

    public static bool Contains(string? s, string filter) => s?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>Auswahl eines Zielordners in Dialogen.</summary>
public sealed record FolderOption(Guid? Id, string Path, int Depth)
{
    public static FolderOption Root { get; } = new(null, "(Oberste Ebene)", 0);
    public string Display => Path;
}

/// <summary>Eingerichtete Datenquelle (Liste auf der Startseite und im Umschalter).</summary>
public sealed partial class RecentFileViewModel(string path, bool isCurrent = false) : ObservableObject
{
    public string Path { get; } = path;
    public bool IsCurrent { get; } = isCurrent;
    public bool CanRemove => !IsCurrent;

    private readonly ITDesk.Data.Server.ServerProfile? _server =
        ITDesk.Data.Server.ServerProfile.TryParse(path, out var p) ? p : null;

    public ITDesk.Data.Server.ServerProfile? Server => _server;
    public bool IsServer => _server is not null;
    public string Name => _server?.DisplayName ?? System.IO.Path.GetFileNameWithoutExtension(Path);
    public string Directory => _server is { } s ? $"{s.Product} · {s.Username}@{s.Host}:{s.Port}" : System.IO.Path.GetDirectoryName(Path) ?? "";
    public Avalonia.Media.Geometry Icon => IsServer ? Controls.Icons.Database : Controls.Icons.File;

    /// <summary>Original-Logo des Datenbankservers (PostgreSQL, SQL Server) bzw. IT-Desk-Logo bei .itdesk-Dateien.</summary>
    public Avalonia.Media.IImage? Logo => Controls.VendorLogo.ForLocation(Path);
    public bool HasLogo => Logo is not null;
    public bool HasNoLogo => !HasLogo;

    // ---- Zustandspunkt (nur Datenbanken) ----

    /// <summary>Erreichbarkeit: bei der aktiven Quelle aus dem Verbindungszustand, sonst aus der Port-Prüfung.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DotBrush), nameof(DotToolTip))]
    public partial ServerReachabilityState Reachability { get; set; }

    public bool ShowDot => IsServer;

    public Avalonia.Media.IBrush DotBrush => Reachability switch
    {
        ServerReachabilityState.Reachable => Controls.Palette.Success,
        ServerReachabilityState.Unreachable => Controls.Palette.Warning,
        _ => Controls.Icons.SlateBrush,
    };

    public string DotToolTip => (IsCurrent, Reachability) switch
    {
        (true, ServerReachabilityState.Reachable) => "Online – mit der Datenbank verbunden",
        (true, ServerReachabilityState.Unreachable) => "Offline – es wird mit der lokalen Kopie gearbeitet",
        (true, _) => "Verbinde …",
        (false, ServerReachabilityState.Reachable) => "Server erreichbar",
        (false, ServerReachabilityState.Unreachable) => "Server nicht erreichbar",
        _ => "Wird geprüft …",
    };
}

/// <summary>Erreichbarkeit einer Datenbank-Datenquelle für den Zustandspunkt.</summary>
public enum ServerReachabilityState
{
    Unknown,
    Reachable,
    Unreachable,
}
