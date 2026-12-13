using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

/// <summary>Werkzeuge → Befehlsbausteine: persönliche Bausteine anlegen, ändern, löschen.</summary>
public sealed partial class SnippetsDialogViewModel : DialogViewModel
{
    public SnippetsDialogViewModel(IEnumerable<CommandSnippet> snippets)
    {
        Rows = new ObservableCollection<SnippetRow>(snippets.Select(s => new SnippetRow(s)));
        Selected = Rows.FirstOrDefault();
    }

    public override string Title => "Befehlsbausteine";
    public override string ConfirmText => "Speichern";

    public ObservableCollection<SnippetRow> Rows { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    public partial SnippetRow? Selected { get; set; }

    public bool HasSelection => Selected is not null;

    [RelayCommand]
    private void Add()
    {
        var row = new SnippetRow(new CommandSnippet { Name = "Neuer Baustein" });
        Rows.Add(row);
        Selected = row;
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Remove()
    {
        if (Selected is not { } row) return;
        var index = Rows.IndexOf(row);
        Rows.Remove(row);
        Selected = Rows.Count == 0 ? null : Rows[Math.Min(index, Rows.Count - 1)];
    }

    // ---- Katalog: fertige Bausteine je System auswählen ----

    [ObservableProperty] public partial bool IsCatalogOpen { get; set; }

    [ObservableProperty] public partial string CatalogFilter { get; set; } = "";

    public IReadOnlyList<CatalogGroupRow> CatalogGroups { get; } =
        [.. SnippetCatalog.Groups.Select(g => new CatalogGroupRow(g))];

    public int CatalogChecked => CatalogGroups.Sum(g => g.Items.Count(i => i.IsChecked));
    public bool HasCatalogChecked => CatalogChecked > 0;
    public string TakeCatalogText => CatalogChecked switch
    {
        0 => "Übernehmen",
        1 => "1 Baustein übernehmen",
        var n => $"{n} Bausteine übernehmen",
    };

    partial void OnCatalogFilterChanged(string value)
    {
        foreach (var g in CatalogGroups) g.ApplyFilter(value);
    }

    [RelayCommand]
    private void OpenCatalog()
    {
        // Schon übernommene Bausteine (gleicher Befehl) markieren statt doppelt anbieten.
        var existing = Rows.Select(r => r.Text.Trim()).ToHashSet(StringComparer.Ordinal);
        foreach (var g in CatalogGroups)
            foreach (var i in g.Items)
            {
                i.AlreadyAdded = existing.Contains(i.Item.Text.Trim());
                i.IsChecked = false;
                i.Changed = NotifyCatalog;
            }
        CatalogFilter = "";
        NotifyCatalog();
        IsCatalogOpen = true;
    }

    [RelayCommand]
    private void CloseCatalog() => IsCatalogOpen = false;

    [RelayCommand]
    private void TakeCatalog()
    {
        SnippetRow? first = null;
        foreach (var i in CatalogGroups.SelectMany(g => g.Items).Where(i => i.IsChecked && !i.AlreadyAdded))
        {
            var row = new SnippetRow(i.Item.ToSnippet());
            Rows.Add(row);
            first ??= row;
        }
        IsCatalogOpen = false;
        if (first is not null) Selected = first;
    }

    private void NotifyCatalog()
    {
        OnPropertyChanged(nameof(CatalogChecked));
        OnPropertyChanged(nameof(HasCatalogChecked));
        OnPropertyChanged(nameof(TakeCatalogText));
    }

    /// <summary>Gespeicherte Bausteine; ganz leere Zeilen entfallen.</summary>
    public List<CommandSnippet> ToSnippets() => Rows
        .Where(r => r.Name.Trim().Length > 0 || r.Text.Trim().Length > 0)
        .Select(r => r.ToSnippet())
        .ToList();

    protected override Task<bool> ValidateAsync()
    {
        if (Rows.FirstOrDefault(r => r.Name.Trim().Length == 0 && r.Text.Trim().Length > 0) is { } unnamed)
        {
            Selected = unnamed;
            Error = "Jeder Baustein braucht einen Namen.";
            return Task.FromResult(false);
        }
        return Task.FromResult(true);
    }
}

/// <summary>Bearbeitbare Zeile im Baustein-Dialog.</summary>
public sealed partial class SnippetRow(CommandSnippet source) : ObservableObject
{
    public Guid Id { get; } = source.Id;

    [ObservableProperty] public partial string Name { get; set; } = source.Name;
    [ObservableProperty] public partial string Text { get; set; } = source.Text;
    [ObservableProperty] public partial bool AppendEnter { get; set; } = source.AppendEnter;

    public CommandSnippet ToSnippet() => new() { Id = Id, Name = Name.Trim(), Text = Text, AppendEnter = AppendEnter };
}

/// <summary>Gruppe im Katalog (z. B. „Cisco IOS“), aufklappbar, mit Suchfilter.</summary>
public sealed partial class CatalogGroupRow(CatalogGroup group) : ObservableObject
{
    public string Name { get; } = group.Name;
    public IReadOnlyList<CatalogItemRow> Items { get; } = [.. group.Items.Select(i => new CatalogItemRow(i))];

    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial bool IsVisible { get; set; } = true;

    public void ApplyFilter(string filter)
    {
        var f = filter.Trim();
        foreach (var i in Items)
            i.IsVisible = f.Length == 0 || Name.Contains(f, StringComparison.OrdinalIgnoreCase)
                          || i.Item.Name.Contains(f, StringComparison.OrdinalIgnoreCase)
                          || i.Item.Text.Contains(f, StringComparison.OrdinalIgnoreCase);
        IsVisible = Items.Any(i => i.IsVisible);
        IsExpanded = f.Length > 0 && IsVisible;
    }

    /// <summary>Alle sichtbaren, noch nicht übernommenen Bausteine der Gruppe an- oder abhaken.</summary>
    [RelayCommand]
    private void ToggleAll()
    {
        var candidates = Items.Where(i => i.IsVisible && !i.AlreadyAdded).ToList();
        var check = candidates.Any(i => !i.IsChecked);
        foreach (var i in candidates) i.IsChecked = check;
    }
}

public sealed partial class CatalogItemRow(CatalogSnippet item) : ObservableObject
{
    public CatalogSnippet Item { get; } = item;
    public string Hint => Item.AppendEnter ? "wird sofort ausgeführt" : "nur eintippen – Enter drückst du selbst";

    internal Action? Changed { get; set; }

    [ObservableProperty] public partial bool IsChecked { get; set; }
    [ObservableProperty] public partial bool IsVisible { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheck))]
    public partial bool AlreadyAdded { get; set; }

    public bool CanCheck => !AlreadyAdded;

    partial void OnIsCheckedChanged(bool value) => Changed?.Invoke();
}

