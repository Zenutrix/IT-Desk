using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;
using ITDesk.Data.Server;

namespace ITDesk.App.ViewModels;

/// <summary>Zugriff einer Gruppe oder eines Benutzers auf einen eingeschränkten Ordner.</summary>
public enum AccessLevel { None, Read, Edit }

/// <summary>Benutzergruppe im Berechtigungsfenster (Name und Mitglieder lassen sich bearbeiten).</summary>
public sealed partial class PermissionGroupRow : ObservableObject
{
    private readonly string _original;

    public PermissionGroupRow(Guid id, string? name, IEnumerable<ServerUser> users, IReadOnlyCollection<string> members, bool isNew)
    {
        Id = id;
        IsNew = isNew;
        NameUnreadable = name is null;
        Name = name ?? "";
        foreach (var u in users.Where(u => u.Role != ServerRole.Admin))
        {
            var row = new PermissionMemberRow(u) { IsMember = members.Contains(u.Login) };
            row.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Summary));
            Members.Add(row);
        }
        _original = Snapshot();
    }

    public Guid Id { get; }
    public bool IsNew { get; }
    /// <summary>Name ließ sich nicht entschlüsseln (Schlüsselwechsel mit einer alten Version) – neu vergeben.</summary>
    public bool NameUnreadable { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    public partial string Name { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "(ohne Namen)" : Name.Trim();

    public ObservableCollection<PermissionMemberRow> Members { get; } = [];
    public IEnumerable<string> MemberLogins => Members.Where(m => m.IsMember).Select(m => m.Login);
    public string Summary => Members.Count(m => m.IsMember) switch { 0 => "keine Mitglieder", 1 => "1 Mitglied", var n => $"{n} Mitglieder" };

    public bool IsDirty => IsNew || Snapshot() != _original;
    private string Snapshot() => Name.Trim() + "|" + string.Join(",", MemberLogins.Order(StringComparer.Ordinal));
}

/// <summary>Benutzer als (mögliches) Mitglied einer Gruppe.</summary>
public sealed partial class PermissionMemberRow(ServerUser user) : ObservableObject
{
    public ServerUser User { get; } = user;
    public string Login => User.Login;
    public string Name => User.DisplayName ?? User.Login;
    public bool HasDisplayName => User.DisplayName is not null;
    [ObservableProperty] public partial bool IsMember { get; set; }
}

/// <summary>Zugriff einer Gruppe oder eines einzelnen Benutzers auf einen Ordner: kein Zugriff, lesen oder ändern.</summary>
public sealed partial class PermissionGrant : ObservableObject
{
    public PermissionGrant(PermissionGroupRow group, FolderAclGroup? acl)
    {
        Group = group;
        Level = acl is null ? AccessLevel.None : acl.CanEdit ? AccessLevel.Edit : AccessLevel.Read;
        group.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(PermissionGroupRow.DisplayName)) OnPropertyChanged(nameof(Name));
            if (e.PropertyName is nameof(PermissionGroupRow.Summary)) OnPropertyChanged(nameof(Detail));
        };
    }

    public PermissionGrant(ServerUser user, FolderAclMember? member)
    {
        User = user;
        Level = user.Role == ServerRole.Admin ? AccessLevel.Edit
            : member is null ? AccessLevel.None
            : member.CanEdit && user.Role != ServerRole.ReadOnly ? AccessLevel.Edit : AccessLevel.Read;
    }

    public PermissionGroupRow? Group { get; }
    public ServerUser? User { get; }
    public bool IsGroup => Group is not null;
    public bool IsAdmin => User?.Role == ServerRole.Admin;
    /// <summary>Gehört in die Freigabe (Administratoren sehen ohnehin alles und werden nicht eingetragen).</summary>
    public bool IsSelectable => !IsAdmin;
    /// <summary>„Ändern“ ist möglich (Benutzer mit der Rolle „Nur lesen“ können nie ändern).</summary>
    public bool EditAllowed => IsGroup || User!.Role == ServerRole.User;
    public string Key => IsGroup ? "g:" + Group!.Id : "u:" + User!.Login;

    public string Name => Group?.DisplayName ?? User!.DisplayName ?? User!.Login;

    public string Detail => IsGroup ? "Gruppe · " + Group!.Summary
        : IsAdmin ? "Administrator – sieht immer alles"
        : (User!.DisplayName is not null ? User.Login + " · " : "") + User.Role.Display();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNone), nameof(IsRead), nameof(IsEdit), nameof(HasAccess), nameof(CanEdit))]
    public partial AccessLevel Level { get; set; }

    public bool IsNone => Level == AccessLevel.None;
    public bool IsRead => Level == AccessLevel.Read;
    public bool IsEdit => Level == AccessLevel.Edit;
    public bool HasAccess => Level != AccessLevel.None;
    public bool CanEdit => Level == AccessLevel.Edit;

    /// <summary>Setzt die Stufe; „Ändern“ wird bei Benutzern mit der Rolle „Nur lesen“ zu „Lesen“.</summary>
    public void Apply(AccessLevel level)
    {
        if (IsAdmin) return;
        Level = level == AccessLevel.Edit && !EditAllowed ? AccessLevel.Read : level;
    }

    [RelayCommand]
    private void SetLevel(string? level) => Apply(level switch { "edit" => AccessLevel.Edit, "read" => AccessLevel.Read, _ => AccessLevel.None });
}

/// <summary>
/// Ordner (oder mehrere gleich behandelte Ordner) im Berechtigungsfenster. Steht er in der Liste, ist er eingeschränkt;
/// Ausnahme ist ein aus dem Baum gewählter, bisher offener Ordner, bis „Einschränken“ geklickt wird.
/// </summary>
public sealed partial class PermissionFolderRow : ObservableObject
{
    private string _original = "";

    public PermissionFolderRow(IReadOnlyList<Guid> ids, string title, string path, bool wasRestricted)
    {
        Ids = ids;
        Title = title;
        Path = path;
        WasRestricted = wasRestricted;
    }

    public IReadOnlyList<Guid> Ids { get; }
    public string Title { get; }
    /// <summary>Pfad des Ordners bzw. Liste der Ordner bei Mehrfachauswahl.</summary>
    public string Path { get; }
    public bool HasPath => Path.Length > 0;
    /// <summary>Mindestens einer der Ordner war beim Öffnen des Fensters eingeschränkt.</summary>
    public bool WasRestricted { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    public partial bool IsRestricted { get; set; }

    /// <summary>Erst die Gruppen, dann die Benutzer.</summary>
    public ObservableCollection<PermissionGrant> Grants { get; } = [];

    [ObservableProperty] public partial string? InheritedText { get; set; }
    [ObservableProperty] public partial string? NoteText { get; set; }

    public string Summary
    {
        get
        {
            if (!IsRestricted) return "noch für alle sichtbar";
            var g = Grants.Count(x => x.IsGroup && x.HasAccess);
            var u = Grants.Count(x => !x.IsGroup && x.IsSelectable && x.HasAccess);
            if (g == 0 && u == 0) return "nur Administratoren";
            var parts = new List<string>();
            if (g > 0) parts.Add(g == 1 ? "1 Gruppe" : $"{g} Gruppen");
            if (u > 0) parts.Add(u == 1 ? "1 Benutzer" : $"{u} Benutzer");
            return string.Join(", ", parts);
        }
    }

    public PermissionGrant? GrantFor(PermissionGroupRow group) => Grants.FirstOrDefault(g => g.Group == group);

    public void Add(PermissionGrant grant, int? index = null)
    {
        grant.PropertyChanged += OnGrantChanged;
        if (index is { } i) Grants.Insert(i, grant); else Grants.Add(grant);
    }

    public void Remove(PermissionGrant grant)
    {
        grant.PropertyChanged -= OnGrantChanged;
        Grants.Remove(grant);
        OnPropertyChanged(nameof(Summary));
    }

    private void OnGrantChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PermissionGrant.Level)) OnPropertyChanged(nameof(Summary));
    }

    /// <summary>Übernimmt die Stufen eines anderen Ordners (gleiche Gruppen und Benutzer).</summary>
    public void CopyFrom(PermissionFolderRow other)
    {
        IsRestricted = true;
        var levels = other.Grants.ToDictionary(g => g.Key, g => g.Level);
        foreach (var g in Grants) g.Apply(levels.GetValueOrDefault(g.Key));
    }

    public void MarkClean() => _original = Snapshot();
    /// <summary>Beim Speichern auf jeden Fall schreiben (z. B. mehrere Ordner mit bisher unterschiedlichen Rechten).</summary>
    public void MarkDirty() => _original = "\0";
    public bool IsDirty => Snapshot() != _original;

    private string Snapshot() => !IsRestricted ? "-" :
        string.Join(",", Grants.Where(g => g.IsSelectable && g.HasAccess && g.Group is not { IsNew: true }).Select(g => $"{g.Key}:{g.CanEdit}").Order(StringComparer.Ordinal))
        + "|" + string.Join(",", Grants.Where(g => g.HasAccess && g.Group is { IsNew: true }).Select(g => g.Key));
}

/// <summary>Zeile der Ansicht „Nach Benutzer“: Was darf der gewählte Benutzer in einem eingeschränkten Ordner?</summary>
public sealed record PermissionUserAccess(string Folder, string Access, string Via, bool Denied);

/// <summary>Freigabe der gewählten Gruppe für einen Ordner (Bereich „Gruppen“).</summary>
public sealed record GroupFolderAccess(PermissionFolderRow Folder, PermissionGrant Grant);

/// <summary>
/// Team → Berechtigungen (nur Administratoren): alle eingeschränkten Ordner an einem Ort, Benutzergruppen und eine Übersicht
/// je Benutzer. Änderungen werden erst mit „Speichern“ übertragen.
/// </summary>
public sealed partial class PermissionsDialogViewModel : DialogViewModel
{
    private readonly ServerDataSource _source;
    private readonly IReadOnlyList<Guid> _preselect;
    private readonly string _startTab;
    private Dictionary<Guid, Folder> _folders = [];
    private List<ServerUser> _users = [];
    private readonly List<PermissionGroupRow> _deletedGroups = [];
    /// <summary>Aus der Liste entfernte Ordner, die beim Speichern wieder für alle sichtbar werden.</summary>
    private readonly List<PermissionFolderRow> _openedFolders = [];

    public PermissionsDialogViewModel(ServerDataSource source, IReadOnlyList<Guid> preselectFolders, string startTab = "folders")
    {
        _source = source;
        _preselect = preselectFolders;
        _startTab = startTab;
        _ = LoadAsync();
    }

    public override string Title => "Berechtigungen";
    public override Avalonia.Thickness ContentPadding => new(24, 20, 24, 20);

    [ObservableProperty] public partial bool IsLoading { get; set; } = true;

    // ───────── Reiter ─────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFoldersTab), nameof(IsGroupsTab), nameof(IsUsersTab))]
    public partial string Tab { get; set; } = "folders";

    public bool IsFoldersTab => Tab == "folders";
    public bool IsGroupsTab => Tab == "groups";
    public bool IsUsersTab => Tab == "users";

    [RelayCommand]
    private void ShowTab(string? tab)
    {
        if (tab is "folders" or "groups" or "users") Tab = tab;
        if (tab == "users") RefreshUserAccess();
        if (tab == "groups") RefreshGroupFolders();
    }

    // ───────── Ausstehende Änderungen ─────────

    [ObservableProperty] public partial string? PendingText { get; set; }

    private void RefreshPending()
    {
        var n = Folders.Count(f => f.IsDirty) + _openedFolders.Count + Groups.Count(g => g.IsDirty) + _deletedGroups.Count;
        PendingText = n switch
        {
            0 => null,
            1 => "1 Änderung – wird erst mit „Speichern“ übernommen",
            _ => $"{n} Änderungen – werden erst mit „Speichern“ übernommen",
        };
    }

    // ───────── Ordner ─────────

    public ObservableCollection<PermissionFolderRow> Folders { get; } = [];

    public bool HasNoFolders => Folders.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedFolder), nameof(CopySources))]
    public partial PermissionFolderRow? SelectedFolder { get; set; }

    public bool HasSelectedFolder => SelectedFolder is not null;

    /// <summary>Ordner, die noch nicht in der Liste stehen (zum Hinzufügen).</summary>
    public ObservableCollection<FolderChoice> AddableFolders { get; } = [];

    [ObservableProperty] public partial FolderChoice? FolderToAdd { get; set; }

    partial void OnFolderToAddChanged(FolderChoice? value)
    {
        if (value is null) return;
        SelectedFolder = AddFolder(value);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => FolderToAdd = null);
    }

    public sealed record FolderChoice(Guid Id, string Path)
    {
        public override string ToString() => Path;
    }

    /// <summary>Nimmt einen bisher offenen Ordner eingeschränkt in die Liste auf (anfangs nur Administratoren).</summary>
    private PermissionFolderRow AddFolder(FolderChoice choice)
    {
        // Wurde er in diesem Fenster gerade erst entfernt, die alte Zeile zurückholen.
        if (_openedFolders.FirstOrDefault(f => f.Ids.Count == 1 && f.Ids[0] == choice.Id) is { } reopened)
        {
            _openedFolders.Remove(reopened);
            reopened.IsRestricted = true;
            InsertSorted(reopened);
            AddableFolders.Remove(choice);
            RefreshPending();
            return reopened;
        }
        var row = CreateFolderRow([choice.Id], null);
        row.IsRestricted = true;
        InsertSorted(row);
        AddableFolders.Remove(choice);
        RefreshPending();
        return row;
    }

    private void InsertSorted(PermissionFolderRow row)
    {
        var key = SortKey(row);
        var i = 0;
        while (i < Folders.Count && string.Compare(SortKey(Folders[i]), key, StringComparison.CurrentCultureIgnoreCase) <= 0) i++;
        Folders.Insert(i, row);
        OnPropertyChanged(nameof(HasNoFolders));
    }

    private string SortKey(PermissionFolderRow row) => row.Ids.Count == 1 ? FolderPath(row.Ids[0]) : "";

    /// <summary>Einschränkung aufheben: Der Ordner verschwindet aus der Liste und ist nach dem Speichern wieder für alle sichtbar.</summary>
    [RelayCommand]
    private void RemoveFolder(PermissionFolderRow? row)
    {
        row ??= SelectedFolder;
        if (row is null) return;
        var index = Folders.IndexOf(row);
        Folders.Remove(row);
        row.IsRestricted = false;
        if (row.WasRestricted) _openedFolders.Add(row);
        foreach (var id in row.Ids.Where(_folders.ContainsKey))
        {
            var choice = new FolderChoice(id, FolderPath(id));
            var i = 0;
            while (i < AddableFolders.Count && string.Compare(AddableFolders[i].Path, choice.Path, StringComparison.CurrentCultureIgnoreCase) < 0) i++;
            AddableFolders.Insert(i, choice);
        }
        if (SelectedFolder == row || SelectedFolder is null)
            SelectedFolder = Folders.Count == 0 ? null : Folders[Math.Clamp(index, 0, Folders.Count - 1)];
        OnPropertyChanged(nameof(HasNoFolders));
        OnPropertyChanged(nameof(CopySources));
        RefreshPending();
    }

    [RelayCommand]
    private void Restrict()
    {
        if (SelectedFolder is null) return;
        SelectedFolder.IsRestricted = true;
    }

    /// <summary>Schnell: allen Gruppen und Benutzern des gewählten Ordners dieselbe Stufe geben.</summary>
    [RelayCommand]
    private void SetAll(string? level)
    {
        if (SelectedFolder is not { } f) return;
        f.IsRestricted = true;
        var l = level switch { "edit" => AccessLevel.Edit, "read" => AccessLevel.Read, _ => AccessLevel.None };
        foreach (var g in f.Grants) g.Apply(l);
    }

    /// <summary>Andere Ordner der Liste als Vorlage für „Rechte übernehmen von …“.</summary>
    public IReadOnlyList<PermissionFolderRow> CopySources => [.. Folders.Where(f => f != SelectedFolder && f.IsRestricted)];

    [ObservableProperty] public partial PermissionFolderRow? CopySource { get; set; }

    partial void OnCopySourceChanged(PermissionFolderRow? value)
    {
        if (value is null || SelectedFolder is null) return;
        SelectedFolder.CopyFrom(value);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => CopySource = null);
    }

    /// <summary>„Diese Rechte auch für … übernehmen“: Ziel ist ein noch offener Ordner.</summary>
    [ObservableProperty] public partial FolderChoice? ApplyTarget { get; set; }

    partial void OnApplyTargetChanged(FolderChoice? value)
    {
        if (value is null || SelectedFolder is not { } template) return;
        var row = AddFolder(value);
        row.CopyFrom(template);
        AppliedText = $"Gleiche Rechte für „{row.Title}“ übernommen.";
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ApplyTarget = null);
    }

    [ObservableProperty] public partial string? AppliedText { get; set; }

    partial void OnSelectedFolderChanged(PermissionFolderRow? value) => AppliedText = null;

    // ───────── Gruppen ─────────

    public ObservableCollection<PermissionGroupRow> Groups { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedGroup))]
    public partial PermissionGroupRow? SelectedGroup { get; set; }

    partial void OnSelectedGroupChanged(PermissionGroupRow? value) => RefreshGroupFolders();

    public bool HasSelectedGroup => SelectedGroup is not null;
    public bool HasNoGroups => Groups.Count == 0;

    /// <summary>Ordner, für die die gewählte Gruppe eine Stufe hat (eingeschränkte Ordner der Liste).</summary>
    public ObservableCollection<GroupFolderAccess> SelectedGroupFolders { get; } = [];

    public bool HasNoGroupFolders => SelectedGroupFolders.Count == 0;

    private void RefreshGroupFolders()
    {
        SelectedGroupFolders.Clear();
        if (SelectedGroup is { } g)
            foreach (var f in Folders.Where(f => f.IsRestricted))
                if (f.GrantFor(g) is { } grant) SelectedGroupFolders.Add(new GroupFolderAccess(f, grant));
        OnPropertyChanged(nameof(HasNoGroupFolders));
    }

    /// <summary>Gewählte Gruppe einem weiteren Ordner freigeben (Bereich „Gruppen“), anfangs mit „Lesen“.</summary>
    [ObservableProperty] public partial FolderChoice? GroupFolderToAdd { get; set; }

    partial void OnGroupFolderToAddChanged(FolderChoice? value)
    {
        if (value is null || SelectedGroup is not { } g) return;
        var row = AddFolder(value);
        row.GrantFor(g)?.Apply(AccessLevel.Read);
        RefreshGroupFolders();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => GroupFolderToAdd = null);
    }

    [RelayCommand]
    private void NewGroup()
    {
        var row = new PermissionGroupRow(Guid.NewGuid(), "Neue Gruppe", _users, [], isNew: true);
        row.PropertyChanged += (_, _) => RefreshPending();
        Groups.Add(row);
        foreach (var f in Folders.Concat(_openedFolders)) AddGrant(f, row, null);
        Tab = "groups";
        SelectedGroup = row;
        OnPropertyChanged(nameof(HasNoGroups));
        RefreshPending();
    }

    [RelayCommand]
    private void DeleteGroup(PermissionGroupRow? group)
    {
        group ??= SelectedGroup;
        if (group is null) return;
        var index = Groups.IndexOf(group);
        Groups.Remove(group);
        if (!group.IsNew) _deletedGroups.Add(group);
        foreach (var f in Folders.Concat(_openedFolders))
            if (f.GrantFor(group) is { } grant) f.Remove(grant);
        if (SelectedGroup == group || SelectedGroup is null)
            SelectedGroup = Groups.Count == 0 ? null : Groups[Math.Clamp(index, 0, Groups.Count - 1)];
        OnPropertyChanged(nameof(HasNoGroups));
        RefreshPending();
    }

    // ───────── Benutzer ─────────

    public ObservableCollection<ServerUser> Users { get; } = [];

    [ObservableProperty] public partial ServerUser? SelectedUser { get; set; }

    partial void OnSelectedUserChanged(ServerUser? value) => RefreshUserAccess();

    public ObservableCollection<PermissionUserAccess> UserAccess { get; } = [];

    [ObservableProperty] public partial string? UserAccessHint { get; set; }

    private void RefreshUserAccess()
    {
        UserAccess.Clear();
        if (SelectedUser is not { } user)
        {
            UserAccessHint = "Wähle einen Benutzer.";
            return;
        }
        if (user.Role == ServerRole.Admin)
        {
            UserAccessHint = "Administratoren sehen und ändern immer alles.";
            return;
        }

        // Stand laut Fenster (inkl. ungespeicherter Änderungen), Mehrfachzeilen auf einzelne Ordner verteilt.
        var rules = new Dictionary<Guid, PermissionFolderRow>();
        foreach (var f in Folders.Where(f => f.IsRestricted))
            foreach (var id in f.Ids) rules[id] = f;

        (bool See, bool Edit, string Via) Own(PermissionFolderRow f)
        {
            bool see = false, edit = false;
            var via = new List<string>();
            foreach (var g in f.Grants.Where(g => g.HasAccess))
            {
                if (g.User is { } u && u.Login == user.Login) via.Add("direkt");
                else if (g.Group is { } grp && grp.MemberLogins.Contains(user.Login)) via.Add($"Gruppe „{grp.DisplayName}“");
                else continue;
                see = true;
                edit |= g.CanEdit;
            }
            return (see, edit && user.Role != ServerRole.ReadOnly, string.Join(", ", via));
        }

        foreach (var (id, row) in rules.OrderBy(r => FolderPath(r.Key), StringComparer.CurrentCultureIgnoreCase))
        {
            var (see, edit, via) = Own(row);
            // Übergeordnete Einschränkungen gelten zusätzlich.
            string? blockedBy = null;
            var parent = _folders.GetValueOrDefault(id)?.ParentId;
            for (var depth = 0; parent is { } pid && depth < 1000; depth++)
            {
                if (rules.TryGetValue(pid, out var pr))
                {
                    var (ps, pe, _) = Own(pr);
                    if (!ps) { blockedBy = _folders.GetValueOrDefault(pid)?.Name ?? "?"; see = false; edit = false; break; }
                    edit &= pe;
                }
                parent = _folders.GetValueOrDefault(pid)?.ParentId;
            }
            var access = !see ? "kein Zugriff" : edit ? "lesen und ändern" : "nur lesen";
            var why = blockedBy is not null ? $"gesperrt durch „{blockedBy}“" : see ? via : "";
            UserAccess.Add(new PermissionUserAccess(FolderPath(id), access, why, !see));
        }
        UserAccessHint = UserAccess.Count == 0
            ? "Es gibt keine eingeschränkten Ordner – alle sehen alles laut ihrer Rolle."
            : "Alle anderen Ordner sieht der Benutzer laut seiner Rolle.";
    }

    // ───────── Laden ─────────

    private async Task LoadAsync()
    {
        try
        {
            var usersTask = _source.GetUsersAsync();
            var aclsTask = _source.GetFolderAclsAsync();
            var groupsTask = _source.GetGroupsAsync();
            _folders = (await _source.GetFoldersAsync()).ToDictionary(f => f.Id);
            _users = (await usersTask).OrderBy(u => u.Role == ServerRole.Admin)
                .ThenBy(u => u.DisplayName ?? u.Login, StringComparer.CurrentCultureIgnoreCase).ToList();
            var acls = (await aclsTask).Where(a => _folders.ContainsKey(a.FolderId)).ToDictionary(a => a.FolderId);
            var groups = await groupsTask;

            foreach (var g in groups.OrderBy(g => g.Name ?? "", StringComparer.CurrentCultureIgnoreCase))
            {
                var row = new PermissionGroupRow(g.Id, g.Name, _users, g.Members.ToHashSet(), isNew: false);
                row.PropertyChanged += (_, _) => RefreshPending();
                Groups.Add(row);
            }
            OnPropertyChanged(nameof(HasNoGroups));
            foreach (var u in _users) Users.Add(u);

            var pre = _preselect.Where(_folders.ContainsKey).Distinct().ToList();
            PermissionFolderRow? select = null;
            if (pre.Count > 1)
            {
                // Mehrere Ordner gemeinsam: übernimmt den Stand des ersten, Speichern setzt bei allen denselben.
                var names = pre.Select(FolderPath).ToList();
                var first = acls.GetValueOrDefault(pre[0]);
                select = CreateFolderRow(pre, first, $"{pre.Count} Ordner", string.Join(" · ", names),
                    wasRestricted: pre.Any(acls.ContainsKey));
                var same = pre.All(id => SameAcl(acls.GetValueOrDefault(id), first));
                select.NoteText = same ? "Speichern setzt bei allen gewählten Ordnern dieselben Rechte."
                    : "Die gewählten Ordner haben bisher unterschiedliche Rechte. Angezeigt ist der Stand des ersten; Speichern setzt bei allen dieselben.";
                select.MarkClean();
                if (!same) select.MarkDirty();
                Folders.Add(select);
            }
            foreach (var acl in acls.Values.OrderBy(a => FolderPath(a.FolderId), StringComparer.CurrentCultureIgnoreCase))
            {
                if (pre.Count > 1 && pre.Contains(acl.FolderId)) continue;
                var row = CreateFolderRow([acl.FolderId], acl);
                Folders.Add(row);
                if (pre.Count == 1 && pre[0] == acl.FolderId) select = row;
            }
            if (pre.Count == 1 && select is null)
            {
                // Bisher offener Ordner aus dem Baum: zum Einschränken oben in die Liste aufnehmen.
                select = CreateFolderRow([pre[0]], null);
                Folders.Insert(0, select);
            }

            foreach (var f in _folders.Values.Where(f => Folders.All(r => !r.Ids.Contains(f.Id)))
                         .Select(f => new FolderChoice(f.Id, FolderPath(f.Id)))
                         .OrderBy(c => c.Path, StringComparer.CurrentCultureIgnoreCase))
                AddableFolders.Add(f);

            foreach (var row in Folders.Where(r => r.Ids.Count == 1)) row.InheritedText = Inherited(row.Ids[0]);
            OnPropertyChanged(nameof(HasNoFolders));
            SelectedFolder = select ?? Folders.FirstOrDefault();
            SelectedGroup = Groups.FirstOrDefault();
            SelectedUser = _users.FirstOrDefault(u => u.Role != ServerRole.Admin) ?? _users.FirstOrDefault();
            ShowTab(_startTab);
            RefreshPending();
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

    private static bool SameAcl(FolderAcl? a, FolderAcl? b)
    {
        if (a is null || b is null) return a is null && b is null;
        static string Key(FolderAcl x) =>
            string.Join(",", x.Members.Select(m => $"{m.Login}:{m.CanEdit}").Order(StringComparer.Ordinal)) + "|" +
            string.Join(",", x.Groups.Select(g => $"{g.GroupId}:{g.CanEdit}").Order(StringComparer.Ordinal));
        return Key(a) == Key(b);
    }

    private PermissionFolderRow CreateFolderRow(IReadOnlyList<Guid> ids, FolderAcl? acl, string? title = null, string? path = null, bool? wasRestricted = null)
    {
        var single = ids.Count == 1 ? ids[0] : (Guid?)null;
        var row = new PermissionFolderRow(ids,
            title ?? _folders.GetValueOrDefault(ids[0])?.Name ?? "?",
            path ?? (single is { } s ? ParentPath(s) : ""),
            wasRestricted ?? acl is not null)
        {
            IsRestricted = acl is not null,
        };
        foreach (var g in Groups) AddGrant(row, g, acl?.Groups.FirstOrDefault(x => x.GroupId == g.Id));
        foreach (var u in _users) row.Add(new PermissionGrant(u, acl?.Members.FirstOrDefault(m => m.Login == u.Login)));
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(PermissionFolderRow.Summary) or nameof(PermissionFolderRow.IsRestricted)) RefreshPending();
            if (e.PropertyName is nameof(PermissionFolderRow.IsRestricted)) OnPropertyChanged(nameof(CopySources));
        };
        if (single is { } id) row.InheritedText = Inherited(id);
        row.MarkClean();
        return row;
    }

    private static void AddGrant(PermissionFolderRow row, PermissionGroupRow group, FolderAclGroup? acl)
    {
        // Gruppen stehen vor den Benutzern.
        var index = row.Grants.Count(g => g.IsGroup);
        row.Add(new PermissionGrant(group, acl), index);
    }

    /// <summary>Hinweis auf Einschränkungen übergeordneter Ordner (laut gespeichertem Stand der Liste).</summary>
    private string? Inherited(Guid id)
    {
        var names = new List<string>();
        var parent = _folders.GetValueOrDefault(id)?.ParentId;
        for (var depth = 0; parent is { } pid && depth < 1000; depth++)
        {
            if (Folders.Any(f => f.IsRestricted && f.Ids.Contains(pid))) names.Add($"„{_folders[pid].Name}“");
            parent = _folders.GetValueOrDefault(pid)?.ParentId;
        }
        return names.Count == 0 ? null
            : $"Zusätzlich gilt die Einschränkung von {string.Join(", ", names)}. Wer dort keinen Zugriff hat, sieht diesen Ordner auch hier nicht.";
    }

    private string ParentPath(Guid id)
    {
        var parts = new List<string>();
        var parent = _folders.GetValueOrDefault(id)?.ParentId;
        for (var depth = 0; parent is { } pid && depth < 1000 && _folders.TryGetValue(pid, out var pf); depth++)
        {
            parts.Insert(0, pf.Name);
            parent = pf.ParentId;
        }
        return string.Join(" / ", parts);
    }

    private string FolderPath(Guid id)
    {
        var parent = ParentPath(id);
        var name = _folders.GetValueOrDefault(id)?.Name ?? id.ToString();
        return parent.Length == 0 ? name : $"{parent} / {name}";
    }

    // ───────── Speichern ─────────

    /// <summary>Anzahl gespeicherter Ordner (für die Statusmeldung).</summary>
    public int SavedFolders { get; private set; }

    protected override async Task<bool> ValidateAsync()
    {
        if (IsLoading) return false;
        var names = Groups.Select(g => g.Name.Trim()).ToList();
        if (Groups.FirstOrDefault(g => g.Name.Trim().Length == 0) is { } unnamed)
        {
            Tab = "groups";
            SelectedGroup = unnamed;
            Error = "Jede Gruppe braucht einen Namen.";
            return false;
        }
        if (names.GroupBy(n => n, StringComparer.CurrentCultureIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } dup)
        {
            Tab = "groups";
            Error = $"Den Gruppennamen „{dup.Key}“ gibt es zweimal.";
            return false;
        }

        try
        {
            foreach (var g in _deletedGroups) await _source.DeleteGroupAsync(g.Id);
            _deletedGroups.Clear();
            foreach (var g in Groups.Where(g => g.IsDirty)) await _source.SaveGroupAsync(g.Id, g.Name, g.MemberLogins.ToList());

            SavedFolders = 0;
            foreach (var f in _openedFolders)
                foreach (var id in f.Ids)
                {
                    await _source.SetFolderAclAsync(id, null, null);
                    SavedFolders++;
                }
            _openedFolders.Clear();
            foreach (var f in Folders.Where(f => f.IsDirty))
            {
                IReadOnlyList<FolderAclMember>? members = f.IsRestricted
                    ? f.Grants.Where(g => g.User is not null && g.IsSelectable && g.HasAccess).Select(g => new FolderAclMember(g.User!.Login, g.CanEdit)).ToList()
                    : null;
                IReadOnlyList<FolderAclGroup>? groups = f.IsRestricted
                    ? f.Grants.Where(g => g.Group is not null && g.HasAccess).Select(g => new FolderAclGroup(g.Group!.Id, g.CanEdit)).ToList()
                    : null;
                foreach (var id in f.Ids)
                {
                    await _source.SetFolderAclAsync(id, members, groups);
                    SavedFolders++;
                }
                f.MarkClean();
            }
            return true;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return false;
        }
    }
}
