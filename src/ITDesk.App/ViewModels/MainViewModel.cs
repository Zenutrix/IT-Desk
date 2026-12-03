using System.Collections.ObjectModel;

namespace ITDesk.App.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    // Platzhalter, bis die Datenquelle (.itdesk / PostgreSQL / SQL Server) angebunden ist.
    public string DataSourceName { get; } = "Keine Datenquelle geöffnet";

    public ObservableCollection<FolderNode> Folders { get; } =
    [
        new("Kunden", [new("Kunde A", []), new("Kunde B", [])]),
        new("Intern", [new("Server", []), new("Netzwerk", [])]),
    ];
}

public sealed record FolderNode(string Name, ObservableCollection<FolderNode> Children);
