using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ITDesk.App.ViewModels;

/// <summary>
/// Erster Schritt des RDM-Imports: welche Dateien? Die .rdm ist Pflicht (Ordner, Einträge, Einstellungen),
/// die CSV nur, wenn auch Passwörter übernommen werden sollen.
/// </summary>
public sealed partial class RdmImportStartDialogViewModel(
    Func<Task<string?>> pickRdm, Func<Task<string?>> pickCsv) : DialogViewModel
{
    public override string Title => "Aus RDM importieren";
    public override string ConfirmText => "Weiter zur Vorschau";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RdmName), nameof(HasRdm))]
    public partial string? RdmPath { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CsvName), nameof(HasCsv))]
    public partial string? CsvPath { get; set; }

    public bool HasRdm => RdmPath is not null;
    public bool HasCsv => CsvPath is not null;
    public string RdmName => RdmPath is null ? "Keine Datei gewählt" : Path.GetFileName(RdmPath);
    public string CsvName => CsvPath is null ? "Keine Datei gewählt – Passwörter werden dann nicht übernommen" : Path.GetFileName(CsvPath);

    [RelayCommand]
    private async Task BrowseRdm()
    {
        if (await pickRdm() is not { } path) return;
        // Versehentlich die CSV erwischt: dorthin, wo sie hingehört.
        if (path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) { CsvPath = path; Error = "Das ist die CSV – sie gehört ins zweite Feld. Wähle oben bitte die .rdm."; return; }
        RdmPath = path;
        Error = null;
    }

    [RelayCommand]
    private async Task BrowseCsv()
    {
        if (await pickCsv() is not { } path) return;
        if (!path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) { Error = "Hier gehört der CSV-Export hin (Endung .csv)."; return; }
        CsvPath = path;
        Error = null;
    }

    [RelayCommand]
    private void ClearCsv() => CsvPath = null;

    protected override Task<bool> ValidateAsync()
    {
        if (RdmPath is null) { Error = "Bitte zuerst die .rdm-Datei wählen."; return Task.FromResult(false); }
        return Task.FromResult(true);
    }
}
