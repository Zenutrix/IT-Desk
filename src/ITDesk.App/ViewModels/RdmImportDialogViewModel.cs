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

    /// <summary>Nicht oder nicht vollständig übernehmbar oder möglicherweise doppelt.</summary>
    public bool IsProblem => Status != ImportStatus.Ok || DuplicateNote is not null;

    /// <summary>Nach dem Laden der Zugangsdaten aus dem CSV-Export neu anzeigen.</summary>
    public void Refresh()
    {
        foreach (var name in (string[])[nameof(PasswordText), nameof(Status), nameof(StatusBrush), nameof(StatusText), nameof(Issues), nameof(HasIssues), nameof(IsProblem)])
            OnPropertyChanged(name);
    }
}

/// <summary>
/// Datenquelle → Importieren → RDM-Export: Vorschau mit Ampel pro Eintrag, Problembericht, Auswahl. Geschrieben wird erst nach
/// „Übernehmen“, und zwar in einen neuen Ordner (nichts wird überschrieben oder zusammengeführt).
/// </summary>
public sealed partial class RdmImportDialogViewModel : DialogViewModel
{
    private readonly Func<string?, Task> _copy;
    private readonly Func<Task<string?>>? _pickCsv;

    public RdmImportDialogViewModel(string fileName, RdmImportResult result, IEnumerable<Entry> existing, Func<string?, Task> copy,
        Func<Task<string?>>? pickCsv = null)
    {
        FileName = fileName;
        Import = result;
        _copy = copy;
        _pickCsv = pickCsv;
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
        foreach (var r in Rows) VisibleRows.Add(r);
        TargetFolderName = $"RDM-Import {DateTime.Now:dd.MM.yyyy}";
    }

    public override string Title => "Aus RDM importieren";
    public override string ConfirmText => "Übernehmen";
    public override Avalonia.Thickness ContentPadding => new(0);

    public string FileName { get; }
    public RdmImportResult Import { get; }
    public ObservableCollection<RdmImportRow> Rows { get; } = [];

    /// <summary>Angezeigte Zeilen (alle oder nur die mit Problemen).</summary>
    public ObservableCollection<RdmImportRow> VisibleRows { get; } = [];

    public int ProblemCount => Rows.Count(r => r.IsProblem);
    public string ProblemFilterText => $"Nur Probleme ({ProblemCount})";
    public bool HasNoVisibleRows => ShowOnlyProblems && VisibleRows.Count == 0;

    /// <summary>Nur übersprungene, teilweise übernehmbare und mögliche Duplikate zeigen.</summary>
    [ObservableProperty]
    public partial bool ShowOnlyProblems { get; set; }

    partial void OnShowOnlyProblemsChanged(bool value)
    {
        VisibleRows.Clear();
        foreach (var r in Rows.Where(r => !value || r.IsProblem)) VisibleRows.Add(r);
        OnPropertyChanged(nameof(HasNoVisibleRows));
    }

    public IReadOnlyList<string> FileIssues => Import.FileIssues;
    public bool HasFileIssues => Import.FileIssues.Count > 0;
    public string? FileNoteText => Import.FileNotes.Count == 0 ? null : string.Join(" ", Import.FileNotes);
    public bool HasFileNotes => Import.FileNotes.Count > 0 && !HasFileIssues;
    public bool CanImport => Import.CanImport;

    public string SummaryText =>
        $"{Import.Items.Count} Einträge in {Import.FolderPaths.Count} Ordnern: {Import.OkCount} vollständig, {Import.PartialCount} teilweise, {Import.SkippedCount} übersprungen.";
    public string SelectedText => $"{Rows.Count(r => r.Include)} von {Rows.Count} ausgewählt";

    /// <summary>Unterordner aus RDM nachbauen; sonst kommt alles direkt in den neuen Ordner.</summary>
    [ObservableProperty]
    public partial bool KeepFolderStructure { get; set; } = true;

    /// <summary>Ergebnis des CSV-Imports (ohne Werte).</summary>
    [ObservableProperty]
    public partial string? CsvText { get; set; }

    /// <summary>Zugangsdaten aus dem CSV-Export von RDM den Einträgen zuordnen. Gespeichert wird erst bei „Übernehmen“.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadCsvCommand))]
    public partial bool IsLoadingCsv { get; set; }

    private bool CanLoadCsv => !IsLoadingCsv;

    [RelayCommand(CanExecute = nameof(CanLoadCsv))]
    private async Task LoadCsv()
    {
        if (_pickCsv is null || await _pickCsv() is not { } path) return;
        await LoadCsvFromAsync(path);
    }

    /// <summary>Zugangsdaten aus einer bestimmten CSV laden (auch, wenn sie schon beim Öffnen gewählt wurde).</summary>
    public async Task LoadCsvFromAsync(string path)
    {
        if (IsLoadingCsv) return;
        IsLoadingCsv = true;
        CsvText = "CSV wird gelesen und zugeordnet …";
        RdmCsvResult csv;
        RdmMergeResult m;
        try
        {
            // Lesen und Zuordnen im Hintergrund: Bei tausenden Einträgen bleibt das Fenster bedienbar.
            (csv, m) = await Task.Run(() =>
            {
                var read = RdmCredentialCsv.ReadFile(path);
                return (read, read.Issue is null ? RdmCredentialCsv.Merge(Import, read.Credentials) : new RdmMergeResult(0, 0));
            });
        }
        catch (Exception ex) { CsvText = $"Die Datei lässt sich nicht lesen: {ex.Message}"; return; } // auch unerwartete Fehler: Aufruf läuft ohne await
        finally { IsLoadingCsv = false; }
        if (csv.Issue is { } issue) { CsvText = issue; return; }

        foreach (var r in Rows) r.Refresh();
        foreach (var name in (string[])[nameof(SummaryText), nameof(ProblemCount), nameof(ProblemFilterText), nameof(FileNoteText), nameof(HasFileNotes)])
            OnPropertyChanged(name);
        OnShowOnlyProblemsChanged(ShowOnlyProblems);
        CsvText = (m.Passwords == 1 ? "1 Passwort zugeordnet" : $"{m.Passwords} Passwörter zugeordnet")
            + (m.Unmatched > 0 ? $", {m.Unmatched} ohne eindeutigen Eintrag." : ".")
            + " Lösche die CSV nach dem Import.";
    }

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
        foreach (var f in Import.FileNotes) sb.AppendLine($"Hinweis: {f}");
        sb.AppendLine(SummaryText);
        sb.AppendLine();
        foreach (var r in Rows.Where(r => r.HasIssues))
        {
            sb.AppendLine($"[{r.StatusText}] {r.FolderText} › {r.Name} ({r.TypeText})");
            foreach (var i in r.Issues) sb.AppendLine($"    - {i}");
        }
        return sb.ToString();
    }

    /// <summary>Schreibt die Auswahl (vom Hauptfenster gesetzt); läuft bei „Übernehmen“ im offenen Dialog.</summary>
    public Func<IProgress<(int Done, int Total)>, Task>? Commit { get; set; }

    [ObservableProperty]
    public partial bool IsCommitting { get; set; }

    [ObservableProperty]
    public partial double CommitDone { get; set; }

    [ObservableProperty]
    public partial double CommitTotal { get; set; } = 1;

    [ObservableProperty]
    public partial string? CommitText { get; set; }

    protected override async Task<bool> ValidateAsync()
    {
        if (!await CheckAsync()) return false;
        if (Commit is null) return true;
        IsCommitting = true;
        CommitText = "Wird übernommen …";
        try
        {
            await Commit(new Progress<(int Done, int Total)>(p =>
            {
                CommitTotal = Math.Max(1, p.Total);
                CommitDone = p.Done;
                CommitText = $"Wird übernommen: {p.Done} von {p.Total} …";
            }));
        }
        finally { IsCommitting = false; }
        return true;
    }

    private Task<bool> CheckAsync()
    {
        if (!Import.CanImport) { Error = "Diese Datei lässt sich nicht importieren."; return Task.FromResult(false); }
        if (IsLoadingCsv) { Error = "Die Passwörter aus der CSV werden noch zugeordnet – einen Moment."; return Task.FromResult(false); }
        if (string.IsNullOrWhiteSpace(TargetFolderName)) { Error = "Bitte einen Namen für den Importordner eingeben."; return Task.FromResult(false); }
        if (!Rows.Any(r => r.Include)) { Error = "Es ist kein Eintrag zum Übernehmen ausgewählt."; return Task.FromResult(false); }
        return Task.FromResult(true);
    }
}
