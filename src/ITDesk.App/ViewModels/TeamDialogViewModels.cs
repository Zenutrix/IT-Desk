using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;
using ITDesk.Data.Server;

namespace ITDesk.App.ViewModels;

/// <summary>Auswahl im Protokoll-Filter.</summary>
public sealed record AuditFilterOption(string Name, string[]? Tables)
{
    public static IReadOnlyList<AuditFilterOption> Areas { get; } =
    [
        new("Alle Bereiche", null),
        new("Verbindungen (wer war wann verbunden)", [ServerDataSource.ConnectionsTable]),
        new("Sitzungen", ["entries"]),
        new("Ordner", ["folders"]),
        new("Bibliothek (SSH-Schlüssel, Regelsets)", ["objects"]),
        new("Benutzer", ["users"]),
        new("Berechtigungen", ["acl_folders", "acl_members", "acl_groups", "groups", "group_members"]),
        new("Sicherungen", ["backups", ServerDataSource.BackupResultsTable]),
    ];
}

/// <summary>Zeitraum im Protokoll-Filter.</summary>
public sealed record AuditPeriodOption(string Name, int? Days)
{
    public static IReadOnlyList<AuditPeriodOption> All { get; } =
    [
        new("Gesamter Zeitraum", null),
        new("Heute", 0),
        new("Letzte 7 Tage", 7),
        new("Letzte 30 Tage", 30),
        new("Letzte 365 Tage", 365),
    ];
}

/// <summary>Zeile im Protokoll.</summary>
public sealed record AuditRow(string Time, string Login, string Area, string Item, string Action, string Version)
{
    public static AuditRow From(AuditRecord r, string item) => new(
        r.At.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture),
        r.Login,
        r.Table switch
        {
            "entries" => "Sitzung",
            ServerDataSource.ConnectionsTable => "Verbindung",
            "folders" => "Ordner",
            "objects" => "Bibliothek",
            "users" => "Benutzer",
            "acl_folders" => "Berechtigung",
            "acl_members" => "Berechtigung (Benutzer)",
            "acl_groups" => "Berechtigung (Gruppe)",
            "groups" => "Gruppe",
            "group_members" => "Gruppe (Mitglied)",
            "backups" or ServerDataSource.BackupResultsTable => "Sicherung",
            _ => r.Table,
        },
        r.Table switch
        {
            "backups" => r.Item == "restore" ? "Einspielen" : "Sicherung ziehen",
            ServerDataSource.BackupResultsTable => r.Item switch
            {
                "backup-ok" => "Sicherung: geklappt",
                "backup-failed" => "Sicherung: fehlgeschlagen",
                "restore-ok" => "Einspielen: geklappt",
                "restore-failed" => "Einspielen: fehlgeschlagen",
                _ => r.Item,
            },
            _ => item,
        },
        r.Operation switch
        {
            "INSERT" => "angelegt",
            "UPDATE" => "geändert",
            "DELETE" => "gelöscht",
            "PURGE" => "endgültig entfernt",
            "CONNECT" => "verbunden",
            "BACKUP" => r.Table == "backups" ? "gestartet" : "beendet",
            _ => r.Operation,
        },
        r.Version?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "");
}

/// <summary>Team → Protokoll … (nur Administratoren): wer hat wann was geändert, mit Filter und Seiten.</summary>
public sealed partial class AuditLogDialogViewModel : DialogViewModel
{
    private const int PageSize = 100;
    private const string AllLogins = "Alle Benutzer";
    private readonly ServerDataSource _source;
    private int _offset;
    private long _total;
    private bool _ready;
    private int _loadVersion;

    private readonly AuditAnchor? _anchor;
    private readonly Action<AuditAnchor>? _saveAnchor;

    /// <param name="entry">Nur Verbindungen und Änderungen dieser Sitzung zeigen (Kontextmenü „Verbindungsprotokoll …“).</param>
    public AuditLogDialogViewModel(ServerDataSource source, AuditAnchor? anchor = null, Action<AuditAnchor>? saveAnchor = null,
        (Guid Id, string Name)? entry = null)
    {
        _source = source;
        _anchor = anchor;
        _saveAnchor = saveAnchor;
        _entry = entry;
        SelectedLogin = AllLogins;
        SelectedArea = entry is null ? AuditFilterOption.Areas[0] : AuditFilterOption.Areas[1];
        SelectedPeriod = AuditPeriodOption.All[0];
        _ready = true;
        _ = InitAsync();
    }

    public override string Title => "Protokoll";
    public override string ConfirmText => "Schließen";
    public override Avalonia.Thickness ContentPadding => new(0);
    private readonly (Guid Id, string Name)? _entry;

    public string SourceText => _entry is { } e
        ? $"{_source.Profile.DisplayName} · nur Sitzung „{e.Name}“"
        : $"{_source.Profile.DisplayName} · Verbindungen und Änderungen an Sitzungen, Ordnern, Bibliothek, Benutzern und Berechtigungen";

    public ObservableCollection<string> Logins { get; } = [AllLogins];
    public IReadOnlyList<AuditFilterOption> Areas => AuditFilterOption.Areas;
    public IReadOnlyList<AuditPeriodOption> Periods => AuditPeriodOption.All;
    public ObservableCollection<AuditRow> Rows { get; } = [];

    [ObservableProperty]
    public partial string SelectedLogin { get; set; }

    [ObservableProperty]
    public partial AuditFilterOption SelectedArea { get; set; }

    [ObservableProperty]
    public partial AuditPeriodOption SelectedPeriod { get; set; }

    [ObservableProperty]
    public partial bool IsWorking { get; set; }

    [ObservableProperty]
    public partial string PageText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial bool HasRows { get; set; }

    public bool IsEmpty => !HasRows && !IsWorking;

    partial void OnSelectedLoginChanged(string value) => FilterChanged();
    partial void OnSelectedAreaChanged(AuditFilterOption value) => FilterChanged();
    partial void OnSelectedPeriodChanged(AuditPeriodOption value) => FilterChanged();
    partial void OnIsWorkingChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));

    private void FilterChanged()
    {
        if (!_ready) return;
        _offset = 0;
        _ = LoadAsync();
    }

    // ---- Hash-Kette ----

    [ObservableProperty] public partial string ChainText { get; set; } = "Protokoll wird geprüft …";
    [ObservableProperty] public partial bool ChainOk { get; set; }
    [ObservableProperty] public partial bool ChainBroken { get; set; }
    [ObservableProperty] public partial bool ChainChecking { get; set; }

    public static AuditAnchor? ParseAnchor(string value)
    {
        var i = value.IndexOf(':', StringComparison.Ordinal);
        return i > 0 && long.TryParse(value.AsSpan(0, i), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seq)
            ? new AuditAnchor(seq, value[(i + 1)..]) : null;
    }

    [RelayCommand]
    private async Task VerifyChain()
    {
        ChainChecking = true;
        ChainOk = ChainBroken = false;
        ChainText = "Protokoll wird geprüft …";
        try
        {
            var result = await _source.VerifyAuditAsync(_anchor);
            ChainOk = result.Status == AuditChainStatus.Intact;
            ChainBroken = !ChainOk;
            ChainText = ChainOk
                ? result.Message + (_anchor is null ? "" : " Auch der Stand der letzten Prüfung stimmt.")
                : "Achtung: " + result.Message + " Jemand mit direktem Zugriff auf die Datenbank hat das Protokoll verändert.";
            if (ChainOk && result.Latest is { } latest) _saveAnchor?.Invoke(latest);
        }
        catch (Exception ex)
        {
            ChainBroken = true;
            ChainText = "Protokoll konnte nicht geprüft werden: " + ex.Message;
        }
        finally
        {
            ChainChecking = false;
        }
    }

    private async Task InitAsync()
    {
        // Gruppennamen für die Anzeige (der Server kennt sie nur verschlüsselt)
        try { await _source.GetGroupsAsync(); }
        catch (Exception) { /* dann erscheinen Gruppen mit ihrer ID */ }
        await LoadAsync();
        await VerifyChain();
        try
        {
            foreach (var l in await _source.GetAuditLoginsAsync()) Logins.Add(l);
        }
        catch (Exception)
        {
            // Filterliste ist nur eine Hilfe
        }
    }

    private AuditQuery Query()
    {
        DateTimeOffset? from = SelectedPeriod.Days switch
        {
            null => null,
            0 => new DateTimeOffset(DateTime.Today),
            { } d => DateTimeOffset.Now.AddDays(-d),
        };
        return new AuditQuery(
            Login: SelectedLogin == AllLogins ? null : SelectedLogin,
            Tables: SelectedArea.Tables,
            From: from,
            Item: _entry?.Id.ToString(),
            Offset: _offset,
            Limit: PageSize);
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        IsWorking = true;
        Error = null;
        try
        {
            var page = await _source.GetAuditAsync(Query());
            if (version != _loadVersion) return; // inzwischen anderer Filter
            _total = page.Total;
            Rows.Clear();
            foreach (var r in page.Records) Rows.Add(AuditRow.From(r, _source.DescribeAuditItem(r)));
            HasRows = Rows.Count > 0;
            PageText = _total == 0 ? "Keine Einträge" : $"{_offset + 1}–{_offset + Rows.Count} von {_total}";
        }
        catch (Exception ex)
        {
            if (version == _loadVersion) Error = ex.Message;
        }
        finally
        {
            if (version == _loadVersion) IsWorking = false;
            PreviousPageCommand.NotifyCanExecuteChanged();
            NextPageCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanPrevious() => _offset > 0;
    private bool CanNext() => _offset + PageSize < _total;

    [RelayCommand(CanExecute = nameof(CanPrevious))]
    private Task PreviousPage()
    {
        _offset = Math.Max(0, _offset - PageSize);
        return LoadAsync();
    }

    [RelayCommand(CanExecute = nameof(CanNext))]
    private Task NextPage()
    {
        _offset += PageSize;
        return LoadAsync();
    }

    [RelayCommand]
    private Task Refresh() => LoadAsync();
}

/// <summary>Auswahl im Richtlinien-Dialog: wie lange eine Offline-Kopie ohne Verbindung geöffnet werden darf.</summary>
public sealed record OfflineDaysOption(int? Days, string Name)
{
    public static IReadOnlyList<OfflineDaysOption> All { get; } =
    [
        new(null, "Unbegrenzt"),
        new(1, "1 Tag"),
        new(3, "3 Tage"),
        new(7, "1 Woche"),
        new(14, "2 Wochen"),
        new(30, "30 Tage"),
        new(90, "90 Tage"),
    ];
}

/// <summary>Team → Richtlinien (nur Administratoren): Regeln, die für alle Benutzer der Team-Datenbank gelten.</summary>
public sealed partial class TeamPolicyDialogViewModel : DialogViewModel
{
    private readonly ServerDataSource _source;

    public TeamPolicyDialogViewModel(ServerDataSource source)
    {
        _source = source;
        OfflineDays = OfflineDaysOption.All.FirstOrDefault(o => o.Days == source.MaxOfflineDays)
                      ?? new OfflineDaysOption(source.MaxOfflineDays, $"{source.MaxOfflineDays} Tage");
        if (!OfflineDaysOption.All.Contains(OfflineDays)) Options = [.. OfflineDaysOption.All, OfflineDays];
        else Options = OfflineDaysOption.All;
        AllowPasswordManager = source.AllowsPasswordManager;
    }

    /// <summary>Benutzer dürfen Zugangsdaten in ihren eigenen Bitwarden-Tresor übertragen.</summary>
    [ObservableProperty] public partial bool AllowPasswordManager { get; set; }

    public override string Title => "Richtlinien";

    public IReadOnlyList<OfflineDaysOption> Options { get; }

    [ObservableProperty] public partial OfflineDaysOption OfflineDays { get; set; }

    protected override async Task<bool> ValidateAsync()
    {
        try
        {
            if (OfflineDays.Days != _source.MaxOfflineDays) await _source.SetMaxOfflineDaysAsync(OfflineDays.Days);
            if (AllowPasswordManager != _source.AllowsPasswordManager) await _source.SetAllowPasswordManagerAsync(AllowPasswordManager);
            return true;
        }
        catch (Exception ex) when (ex is DataSourceException or ArgumentException)
        {
            Error = ex.Message;
            return false;
        }
    }
}
