using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.Data.Server;

namespace ITDesk.App.ViewModels;

/// <summary>Zeile im Dialog „Berechtigungen“: ein Benutzer der Datenquelle.</summary>
public sealed partial class FolderAclUserRow(ServerUser user) : ObservableObject
{
    public ServerUser User { get; } = user;
    public string Login => User.Login;
    public string Name => User.DisplayName ?? User.Login;
    public bool HasDisplayName => User.DisplayName is not null;
    public bool IsAdmin => User.Role == ServerRole.Admin;
    public bool IsSelectable => !IsAdmin;
    public string RoleText => IsAdmin ? "Administrator – sieht immer alles" : User.Role.Display();

    /// <summary>Darf den Ordner sehen.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggleEdit), nameof(EffectiveEdit))]
    public partial bool HasAccess { get; set; }

    /// <summary>Darf ändern (zusätzlich zur Rolle; „Nur lesen“ bleibt nur lesen).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveEdit))]
    public partial bool CanEdit { get; set; } = true;

    public bool CanToggleEdit => HasAccess && !IsAdmin && User.Role != ServerRole.ReadOnly;

    /// <summary>Anzeige: darf tatsächlich ändern (Rolle und Häkchen).</summary>
    public bool EffectiveEdit => IsAdmin || (HasAccess && CanEdit && User.Role != ServerRole.ReadOnly);
}

/// <summary>
/// Ordner → Berechtigungen … (nur Administratoren einer Server-Datenquelle): Ordner samt Unterordnern auf ausgewählte
/// Benutzer beschränken, wahlweise nur lesend. Ohne Einschränkung gelten die Rollen.
/// </summary>
public sealed partial class FolderAclDialogViewModel : DialogViewModel
{
    private readonly ServerDataSource _source;
    private readonly Guid _folderId;

    public FolderAclDialogViewModel(ServerDataSource source, Guid folderId, string folderName)
    {
        _source = source;
        _folderId = folderId;
        FolderName = folderName;
        _ = LoadAsync();
    }

    public override string Title => "Berechtigungen";
    public string FolderName { get; }
    public string Subtitle => $"Ordner „{FolderName}“ und alles darin";

    public ObservableCollection<FolderAclUserRow> Users { get; } = [];

    [ObservableProperty]
    public partial bool IsLoading { get; set; } = true;

    /// <summary>Nur ausgewählte Benutzer (sonst alle laut Rolle).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpen))]
    public partial bool IsRestricted { get; set; }

    public bool IsOpen
    {
        get => !IsRestricted;
        set => IsRestricted = !value;
    }

    /// <summary>Hinweis auf Einschränkungen übergeordneter Ordner (gelten zusätzlich).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInherited))]
    public partial string? InheritedText { get; set; }

    public bool HasInherited => InheritedText is not null;

    [ObservableProperty]
    public partial string? ChangedText { get; set; }

    private async Task LoadAsync()
    {
        try
        {
            var usersTask = _source.GetUsersAsync();
            var aclsTask = _source.GetFolderAclsAsync();
            var folders = (await _source.GetFoldersAsync()).ToDictionary(f => f.Id);
            var users = await usersTask;
            var acls = (await aclsTask).ToDictionary(a => a.FolderId);

            var own = acls.GetValueOrDefault(_folderId);
            IsRestricted = own is not null;
            if (own is not null)
                ChangedText = $"Zuletzt geändert am {own.UpdatedAt.ToLocalTime():dd.MM.yyyy HH:mm} von {own.UpdatedBy}";

            Users.Clear();
            foreach (var u in users.OrderBy(u => u.Role == ServerRole.Admin).ThenBy(u => u.DisplayName ?? u.Login, StringComparer.CurrentCultureIgnoreCase))
            {
                var member = own?.Members.FirstOrDefault(m => m.Login == u.Login);
                Users.Add(new FolderAclUserRow(u)
                {
                    HasAccess = u.Role == ServerRole.Admin || member is not null,
                    CanEdit = member?.CanEdit ?? true,
                });
            }

            // Übergeordnete Einschränkungen: Wer dort nicht eingetragen ist, sieht auch diesen Ordner nicht.
            var inherited = new List<string>();
            var parent = folders.GetValueOrDefault(_folderId)?.ParentId;
            for (var depth = 0; parent is { } pid && depth < 1000; depth++)
            {
                if (!folders.TryGetValue(pid, out var pf)) break;
                if (acls.TryGetValue(pid, out var pa))
                    inherited.Add($"„{pf.Name}“ ({(pa.Members.Count == 0 ? "nur Administratoren" : string.Join(", ", pa.Members.Select(m => m.CanEdit ? m.Login : m.Login + " (lesen)")))})");
                parent = pf.ParentId;
            }
            InheritedText = inherited.Count == 0 ? null
                : "Zusätzlich gilt die Einschränkung von " + string.Join(", ", inherited)
                  + ". Wer dort nicht eingetragen ist, sieht diesen Ordner auch mit Häkchen hier nicht.";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var u in Users.Where(u => u.IsSelectable)) u.HasAccess = true;
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var u in Users.Where(u => u.IsSelectable)) u.HasAccess = false;
    }

    protected override async Task<bool> ValidateAsync()
    {
        if (IsLoading) return false;
        IReadOnlyList<FolderAclMember>? members = IsRestricted
            ? Users.Where(u => u.IsSelectable && u.HasAccess).Select(u => new FolderAclMember(u.Login, u.CanEdit)).ToList()
            : null;
        try
        {
            await _source.SetFolderAclAsync(_folderId, members);
            return true;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return false;
        }
    }
}

/// <summary>Auswahl im Protokoll-Filter.</summary>
public sealed record AuditFilterOption(string Name, string[]? Tables)
{
    public static IReadOnlyList<AuditFilterOption> Areas { get; } =
    [
        new("Alle Bereiche", null),
        new("Sitzungen", ["entries"]),
        new("Ordner", ["folders"]),
        new("Bibliothek (SSH-Schlüssel, Regelsets)", ["objects"]),
        new("Benutzer", ["users"]),
        new("Berechtigungen", ["acl_folders", "acl_members"]),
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
            "folders" => "Ordner",
            "objects" => "Bibliothek",
            "users" => "Benutzer",
            "acl_folders" => "Berechtigung",
            "acl_members" => "Berechtigung (Benutzer)",
            _ => r.Table,
        },
        item,
        r.Operation switch
        {
            "INSERT" => "angelegt",
            "UPDATE" => "geändert",
            "DELETE" => "gelöscht",
            "PURGE" => "endgültig entfernt",
            _ => r.Operation,
        },
        r.Version?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "");
}

/// <summary>Extras → Protokoll … (nur Administratoren): wer hat wann was geändert, mit Filter und Seiten.</summary>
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

    public AuditLogDialogViewModel(ServerDataSource source, AuditAnchor? anchor = null, Action<AuditAnchor>? saveAnchor = null)
    {
        _source = source;
        _anchor = anchor;
        _saveAnchor = saveAnchor;
        SelectedLogin = AllLogins;
        SelectedArea = AuditFilterOption.Areas[0];
        SelectedPeriod = AuditPeriodOption.All[0];
        _ready = true;
        _ = InitAsync();
    }

    public override string Title => "Protokoll";
    public override string ConfirmText => "Schließen";
    public override Avalonia.Thickness ContentPadding => new(0);
    public string SourceText => $"{_source.Profile.DisplayName} · Änderungen an Sitzungen, Ordnern, Bibliothek, Benutzern und Berechtigungen";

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
