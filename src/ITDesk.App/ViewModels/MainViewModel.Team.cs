using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;
using ITDesk.Data.Server;

namespace ITDesk.App.ViewModels;

// Team-Funktionen der Server-Datenquellen: Ordnerberechtigungen und Protokoll (nur Administratoren).
public partial class MainViewModel
{
    /// <summary>Team → Berechtigungen: für Administratoren immer; gewählte Ordner werden vorausgewählt.</summary>
    public bool CanEditFolderPermissions => IsServerAdmin;

    /// <summary>Eingeschränkte Ordner (nur Administratoren kennen sie) – im Baum mit Schloss markiert.</summary>
    private HashSet<Guid> _restrictedFolders = [];

    private void NotifyTeamCommands()
    {
        OnPropertyChanged(nameof(CanEditFolderPermissions));
        OnPropertyChanged(nameof(ShowFolderPermissions));
        OnPropertyChanged(nameof(CanShowEntryAuditLog));
        FolderPermissionsCommand.NotifyCanExecuteChanged();
        ShowGroupsCommand.NotifyCanExecuteChanged();
        ShowTeamPolicyCommand.NotifyCanExecuteChanged();
        ShowAuditLogCommand.NotifyCanExecuteChanged();
        ShowEntryAuditLogCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanEditFolderPermissions))]
    private Task FolderPermissions() => OpenPermissionsAsync("folders");

    [RelayCommand(CanExecute = nameof(CanEditFolderPermissions))]
    private Task ShowGroups() => OpenPermissionsAsync("groups");

    /// <summary>Team → Richtlinien: z. B. Höchstalter der Offline-Kopien.</summary>
    [RelayCommand(CanExecute = nameof(CanEditFolderPermissions))]
    private async Task ShowTeamPolicy()
    {
        if (_source is not ServerDataSource pg) return;
        if (pg.IsWorkingOffline || pg.State != DataSourceState.Online)
        {
            StatusText = "Richtlinien lassen sich nur mit Verbindung zum Server ändern.";
            return;
        }
        var before = pg.MaxOfflineDays;
        if (await ShowDialogAsync(new TeamPolicyDialogViewModel(pg)) && pg.MaxOfflineDays != before)
            StatusText = pg.MaxOfflineDays is { } d
                ? $"Offline-Kopien gelten jetzt höchstens {d} Tag(e) ohne Verbindung."
                : "Offline-Kopien gelten jetzt unbegrenzt.";
    }

    private async Task OpenPermissionsAsync(string tab)
    {
        if (_source is not ServerDataSource server) return;
        var folders = TreeSelection.OfType<FolderNodeViewModel>().Select(n => n.Folder.Id).ToList();
        var dlg = new PermissionsDialogViewModel(server, folders, tab);
        if (await ShowDialogAsync(dlg))
        {
            StatusText = dlg.SavedFolders == 0 ? "Berechtigungen gespeichert."
                : $"Berechtigungen gespeichert ({dlg.SavedFolders} {(dlg.SavedFolders == 1 ? "Ordner" : "Ordner")}). Die Clients der Betroffenen gleichen sich gleich ab.";
        }
        await RefreshRestrictedFoldersAsync();
    }

    /// <summary>Schlösser im Baum aktualisieren (nur Administratoren eines Team-Servers).</summary>
    private async Task RefreshRestrictedFoldersAsync()
    {
        HashSet<Guid> restricted = [];
        if (_source is ServerDataSource { IsAdmin: true } server)
        {
            try { restricted = (await server.GetFolderAclsAsync()).Select(a => a.FolderId).ToHashSet(); }
            catch (Exception) { return; /* offline: alten Stand behalten */ }
        }
        _restrictedFolders = restricted;
        foreach (var node in AllFolderNodes(Nodes)) node.IsRestricted = restricted.Contains(node.Folder.Id);
    }

    private static IEnumerable<FolderNodeViewModel> AllFolderNodes(IEnumerable<NodeViewModel> nodes)
    {
        foreach (var n in nodes.OfType<FolderNodeViewModel>())
        {
            yield return n;
            foreach (var c in AllFolderNodes(n.Children)) yield return c;
        }
    }

    private bool CanShowAuditLog() => IsServerAdmin;

    [RelayCommand(CanExecute = nameof(CanShowAuditLog))]
    private Task ShowAuditLog() => OpenAuditLogAsync(null);

    /// <summary>Kontextmenü „Verbindungsprotokoll …“: wer war wann mit dieser Sitzung verbunden (nur Administratoren).</summary>
    [RelayCommand(CanExecute = nameof(CanShowAuditLog))]
    private Task ShowEntryAuditLog() =>
        SelectedEntry is { } node ? OpenAuditLogAsync((node.Entry.Id, node.Entry.Name)) : Task.CompletedTask;

    private async Task OpenAuditLogAsync((Guid Id, string Name)? entry)
    {
        if (_source is not ServerDataSource server) return;
        var p = server.Profile;
        var key = $"{p.Kind}|{p.Host}|{p.Port}|{p.Database}".ToLowerInvariant();
        await ShowDialogAsync(new AuditLogDialogViewModel(server,
            _settings.AuditAnchors.TryGetValue(key, out var saved) ? AuditLogDialogViewModel.ParseAnchor(saved) : null,
            anchor =>
            {
                _settings.AuditAnchors[key] = $"{anchor.Seq}:{anchor.HashHex}";
                _settings.Save();
            }, entry));
    }
}
