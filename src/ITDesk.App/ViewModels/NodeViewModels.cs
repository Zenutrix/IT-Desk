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
    public abstract IBrush IconBrush { get; }
    public FolderNodeViewModel? Parent { get; }
    public ObservableCollection<NodeViewModel> Children { get; } = [];

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    /// <summary>Wird aufgerufen, wenn der Benutzer einen Ordner auf-/zuklappt (Zustand bleibt beim Neuaufbau erhalten).</summary>
    public Action<Guid, bool>? ExpandedChanged { get; init; }

    partial void OnIsExpandedChanged(bool value) => ExpandedChanged?.Invoke(Id, value);

    /// <summary>Ordnerpfad, z. B. „Kunden\Beispiel GmbH“.</summary>
    public string ParentPath => Parent is null ? "" : (Parent.ParentPath.Length == 0 ? Parent.Name : $"{Parent.ParentPath}\\{Parent.Name}");
}

public sealed class FolderNodeViewModel(Folder folder, FolderNodeViewModel? parent) : NodeViewModel(parent)
{
    public Folder Folder { get; } = folder;
    public override Guid Id => Folder.Id;
    public override string Name => Folder.Name;
    public override Geometry Icon => Icons.Folder;
    public override IBrush IconBrush => Icons.FolderBrush;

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
    public override Geometry Icon => Icons.ForType(Entry.Type);
    public override IBrush IconBrush => Icons.BrushForType(Entry.Type);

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
    public bool IsFavorite => Entry.IsFavorite;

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

public sealed record RecentFileViewModel(string Path)
{
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
    public string Directory => System.IO.Path.GetDirectoryName(Path) ?? "";
}
