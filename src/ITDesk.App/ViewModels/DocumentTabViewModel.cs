using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Controls;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

/// <summary>Dokument / Notiz (Markdown): Ansicht und Bearbeitung im Tab. Der Text liegt verschlüsselt in den Notizen des Eintrags.</summary>
public sealed partial class DocumentTabViewModel : TabViewModel
{
    public DocumentTabViewModel(MainViewModel main, Entry entry) : base(main)
    {
        EntryId = entry.Id;
        Title = entry.Name;
        ToolTip = entry.Description ?? entry.Name;
        Text = entry.Notes ?? "";
        Draft = Text;
        IsEditing = string.IsNullOrWhiteSpace(Text);
    }

    public Guid EntryId { get; }
    public override Geometry Icon => Icons.Document;
    public override IBrush IconBrush => Icons.BrushForType(ConnectionType.Document);

    [ObservableProperty] public partial string Text { get; set; }
    [ObservableProperty] public partial string Draft { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsViewing))]
    public partial bool IsEditing { get; set; }

    public bool IsViewing => !IsEditing;

    [ObservableProperty] public partial string StatusText { get; set; } = "";

    /// <summary>Nach dem Speichern bzw. einer Änderung im Editor neu laden.</summary>
    public void Refresh(Entry entry)
    {
        Title = entry.Name;
        Text = entry.Notes ?? "";
        if (!IsEditing) Draft = Text;
    }

    [RelayCommand]
    private void Edit()
    {
        Draft = Text;
        IsEditing = true;
    }

    [RelayCommand]
    private void CancelEdit()
    {
        Draft = Text;
        IsEditing = string.IsNullOrWhiteSpace(Text);
        StatusText = "";
    }

    [RelayCommand]
    private async Task Save()
    {
        var saved = await Main.SaveDocumentTextAsync(EntryId, Draft);
        if (!saved) { StatusText = "Speichern fehlgeschlagen – siehe Statusleiste."; return; }
        Text = Draft;
        IsEditing = false;
        StatusText = "";
    }

    /// <summary>Markdown-Kurzhilfe einfügen, wenn das Dokument leer ist.</summary>
    [RelayCommand]
    private void InsertTemplate()
    {
        if (Draft.Trim().Length > 0) return;
        Draft = "# Überschrift\n\nText mit **fett**, *kursiv* und `Code`.\n\n## Checkliste\n\n- [ ] Offen\n- [x] Erledigt\n\n| Gerät | IP |\n|---|---|\n| Switch | 10.0.0.2 |\n\n[Link](https://example.com)\n";
    }
}
