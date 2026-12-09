using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;
using ITDesk.Core.Import;

namespace ITDesk.App.ViewModels;

/// <summary>Eine Zeile der Import-Vorschau.</summary>
public sealed partial class RdmImportRow : ObservableObject
{
    private static readonly IBrush OkBrush = new SolidColorBrush(Color.Parse("#2E9D5B"));
    private static readonly IBrush PartialBrush = new SolidColorBrush(Color.Parse("#E0A030"));
    private static readonly IBrush SkippedBrush = new SolidColorBrush(Color.Parse("#D9534F"));

    public RdmImportRow(RdmImportItem item, string? duplicateNote)
    {
        Item = item;
        DuplicateNote = duplicateNote;
        Include = item.Entry is not null;
    }

    public RdmImportItem Item { get; }
    public string? DuplicateNote { get; }

    public bool CanInclude => Item.Entry is not null;

    /// <summary>Soll der Eintrag übernommen werden? Übersprungene lassen sich nicht anhaken.</summary>
    [ObservableProperty]
    public partial bool Include { get; set; }

    public string Name => Item.Name;
    public string FolderText => Item.FolderPath.Length == 0 ? "–" : Item.FolderPath.Replace("\\", " › ");
    public string TypeText => Item.Entry is { } e ? $"{Item.SourceType} → {ConnectionTypeInfo.DisplayName(e.Type)}" : Item.SourceType;
    public string AddressText => Item.Entry is { } e ? (e.Host ?? e.Url ?? "") + (e.Port is { } p ? $":{p}" : "") : "";
    public string PasswordText => Item.Password is not null ? "Passwort wird übernommen" : "";

    public ImportStatus Status => Item.Status;
    public IBrush StatusBrush => Status switch { ImportStatus.Ok => OkBrush, ImportStatus.Partial => PartialBrush, _ => SkippedBrush };
    public string StatusText => Status switch { ImportStatus.Ok => "Vollständig", ImportStatus.Partial => "Teilweise", _ => "Übersprungen" };

    public IReadOnlyList<string> Issues => DuplicateNote is null ? Item.Issues : [.. Item.Issues, DuplicateNote];
    public bool HasIssues => Issues.Count > 0;
}

/// <summary>
/// Datei → Importieren → RDM-Export: Vorschau mit Ampel pro Eintrag, Problembericht, Auswahl. Geschrieben wird erst nach
/// „Übernehmen“, und zwar in einen neuen Ordner (nichts wird überschrieben oder zusammengeführt).
/// </summary>
public sealed partial class RdmImportDialogViewModel : DialogViewModel
{
    private readonly Func<string?, Task> _copy;

    public RdmImportDialogViewModel(string fileName, RdmImportResult result, IEnumerable<Entry> existing, Func<string?, Task> copy)
    {
        FileName = fileName;
        Import = result;
        _copy = copy;
        var known = existing
            .Where(e => !string.IsNullOrWhiteSpace(e.Name))
            .ToLookup(e => (e.Name.Trim().ToLowerInvariant(), (e.Host ?? e.Url ?? "").Trim().ToLowerInvariant()));
        foreach (var item in result.Items)
        {
            string? dup = null;
            if (item.Entry is { } e && known.Contains((e.Name.Trim().ToLowerInvariant(), (e.Host ?? e.Url ?? "").Trim().ToLowerInvariant())))
                dup = "Möglicherweise schon vorhanden (gleicher Name und Host) – wird trotzdem als neuer Eintrag angelegt.";
            var row = new RdmImportRow(item, dup);
            row.PropertyChanged += (_, a) => { if (a.PropertyName == nameof(RdmImportRow.Include)) OnPropertyChanged(nameof(SelectedText)); };
            Rows.Add(row);
        }
        TargetFolderName = $"RDM-Import {DateTime.Now:dd.MM.yyyy}";
    }

    public override string Title => "Aus RDM importieren";
    public override string ConfirmText => "Übernehmen";
    public override Avalonia.Thickness ContentPadding => new(0);

    public string FileName { get; }
    public RdmImportResult Import { get; }
    public ObservableCollection<RdmImportRow> Rows { get; } = [];

    public IReadOnlyList<string> FileIssues => Import.FileIssues;
    public bool HasFileIssues => Import.FileIssues.Count > 0;
    public bool CanImport => Import.CanImport;

    public string SummaryText =>
        $"{Import.Items.Count} Einträge in {Import.FolderPaths.Count} Ordnern: {Import.OkCount} vollständig, {Import.PartialCount} teilweise, {Import.SkippedCount} übersprungen.";
    public string SelectedText => $"{Rows.Count(r => r.Include)} von {Rows.Count} zum Übernehmen ausgewählt.";

    /// <summary>Neuer Ordner, in den alles kommt.</summary>
    [ObservableProperty]
    public partial string TargetFolderName { get; set; }

    [RelayCommand]
    private void SelectAll() { foreach (var r in Rows.Where(r => r.CanInclude)) r.Include = true; }

    [RelayCommand]
    private void SelectOnlyComplete() { foreach (var r in Rows) r.Include = r.CanInclude && r.Status == ImportStatus.Ok && r.DuplicateNote is null; }

    /// <summary>Problembericht als Text (ohne Passwörter oder Werte nicht übernommener Felder).</summary>
    [RelayCommand]
    private Task CopyReport() => _copy(BuildReport());

    public string BuildReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"RDM-Import aus „{FileName}“ – {DateTime.Now:dd.MM.yyyy HH:mm}");
        foreach (var f in Import.FileIssues) sb.AppendLine($"Datei: {f}");
        sb.AppendLine(SummaryText);
        sb.AppendLine();
        foreach (var r in Rows.Where(r => r.HasIssues))
        {
            sb.AppendLine($"[{r.StatusText}] {r.FolderText} › {r.Name} ({r.TypeText})");
            foreach (var i in r.Issues) sb.AppendLine($"    - {i}");
        }
        return sb.ToString();
    }

    protected override Task<bool> ValidateAsync()
    {
        if (!Import.CanImport) { Error = "Diese Datei lässt sich nicht importieren."; return Task.FromResult(false); }
        if (string.IsNullOrWhiteSpace(TargetFolderName)) { Error = "Bitte einen Namen für den Importordner eingeben."; return Task.FromResult(false); }
        if (!Rows.Any(r => r.Include)) { Error = "Es ist kein Eintrag zum Übernehmen ausgewählt."; return Task.FromResult(false); }
        return Task.FromResult(true);
    }
}
