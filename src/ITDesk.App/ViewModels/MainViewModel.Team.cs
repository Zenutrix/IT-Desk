using CommunityToolkit.Mvvm.Input;
using ITDesk.Data.Server;

namespace ITDesk.App.ViewModels;

// Team-Funktionen der Server-Datenquellen: Ordnerberechtigungen und Protokoll (nur Administratoren).
public partial class MainViewModel
{
    /// <summary>„Berechtigungen …“ im Kontextmenü: nur für Administratoren und nur bei einem Ordner.</summary>
    public bool CanEditFolderPermissions => IsServerAdmin && SelectedFolder is not null;

    private void NotifyTeamCommands()
    {
        OnPropertyChanged(nameof(CanEditFolderPermissions));
        OnPropertyChanged(nameof(ShowFolderPermissions));
        FolderPermissionsCommand.NotifyCanExecuteChanged();
        ShowAuditLogCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanEditFolderPermissions))]
    private async Task FolderPermissions()
    {
        if (_source is not ServerDataSource server || SelectedFolder is not { } node) return;
        var name = node.Folder.Name;
        if (await ShowDialogAsync(new FolderAclDialogViewModel(server, node.Folder.Id, name)))
            StatusText = $"Berechtigungen für „{name}“ gespeichert. Die Clients der Betroffenen gleichen sich gleich ab.";
    }

    private bool CanShowAuditLog() => IsServerAdmin;

    [RelayCommand(CanExecute = nameof(CanShowAuditLog))]
    private async Task ShowAuditLog()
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
            }));
    }
}
