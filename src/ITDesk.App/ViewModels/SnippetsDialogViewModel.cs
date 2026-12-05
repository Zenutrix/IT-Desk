using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

/// <summary>Extras → Befehlsbausteine: persönliche Bausteine anlegen, ändern, löschen.</summary>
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
