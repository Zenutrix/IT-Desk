using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;
using ITDesk.Data.Server;
using ITDesk.Data.Sqlite;

namespace ITDesk.App.ViewModels;

/// <summary>
/// Datenquelle → Sicherung erstellen / Sicherung einspielen: der ganze Inhalt der Datenquelle als eigene, passwortgeschützte
/// <c>.itdesk</c>-Datei (siehe <see cref="DataSourceBackup"/>).
/// </summary>
public partial class MainViewModel
{
    /// <summary>
    /// Sicherungen der Team-Datenbank nur als Administrator mit Verbindung: Jede wird auf dem Server protokolliert und den
    /// anderen Administratoren gemeldet. Eine lokale Datei darf jeder sichern, der sie öffnen kann.
    /// </summary>
    public bool CanCreateBackup => IsOpen && (_source is not ServerDataSource pg || pg.CanBackup);

    public string BackupToolTip => _source switch
    {
        ServerDataSource { IsAdmin: false } => "Sicherungen der Team-Datenbank dürfen nur Administratoren ziehen.",
        ServerDataSource { CanBackup: false } => "Sicherungen gehen nur mit Verbindung zum Server – sie werden dort protokolliert.",
        ServerDataSource => "Verschlüsselte Sicherung als eigene .itdesk-Datei. Wird protokolliert und den anderen Administratoren gemeldet.",
        _ => "Verschlüsselte Sicherung als eigene .itdesk-Datei",
    };

    private void NotifyBackup()
    {
        OnPropertyChanged(nameof(CanCreateBackup));
        OnPropertyChanged(nameof(BackupToolTip));
    }

    /// <summary>Gilt auch fürs Einspielen in die Team-Datenbank: Administrator, online, protokolliert.</summary>
    private async Task<bool> LogTeamBackupAsync(ServerDataSource pg, string kind)
    {
        if (!pg.CanBackup)
        {
            StatusText = BackupToolTip;
            return false;
        }
        try
        {
            await pg.LogBackupAsync(kind);
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"Nicht möglich: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Ausgang nachtragen. Scheitert das (Verbindung weg, Server noch ohne das Update), bleibt es beim Eintrag davor –
    /// deshalb nur ein Hinweis in der Statuszeile, kein Fehler.
    /// </summary>
    private static async Task<string> LogTeamBackupResultAsync(ServerDataSource pg, string kind, bool ok)
    {
        try
        {
            await pg.LogBackupResultAsync(kind, ok);
            return "";
        }
        catch (Exception)
        {
            return " (Ergebnis nicht im Protokoll vermerkt)";
        }
    }

    /// <summary>Ein anderer Administrator hat eine Sicherung gezogen oder eingespielt: deutlich melden.</summary>
    private void OnBackupAlerts(IReadOnlyList<BackupAlert> alerts) => Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
    {
        var lines = string.Join("\n", alerts.Select(a =>
            $"• {a.At.ToLocalTime():dd.MM.yyyy HH:mm} – {a.Login} hat eine Sicherung {(a.IsRestore ? "eingespielt" : "gezogen")}"));
        var dlg = new ConfirmDialogViewModel("Sicherung der Team-Datenbank",
            $"{lines}\n\nWar das nicht abgesprochen, prüfe das Protokoll und ändere bei Bedarf Zugänge.",
            "Protokoll öffnen", danger: false, Controls.Icons.ShieldError) { CancelText = "Schließen" };
        if (await ShowDialogAsync(dlg) && ShowAuditLogCommand.CanExecute(null)) await ShowAuditLogCommand.ExecuteAsync(null);
    });

    /// <summary>Der Backup-Dienst meldet einen Fehlschlag oder einen überfälligen Lauf – das sehen alle Benutzer.</summary>
    private void OnBackupServiceAlert(BackupServiceAlert alert) => Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
    {
        var when = alert.At.ToLocalTime().ToString("dd.MM.yyyy HH:mm", System.Globalization.CultureInfo.CurrentCulture);
        var reason = alert.Problem switch
        {
            BackupProblem.Dump => "Die Datenbank ließ sich nicht sichern.",
            BackupProblem.Targets => alert.FailedTargets == 1
                ? "Gesichert, aber ein Ablageort war nicht erreichbar."
                : $"Gesichert, aber {alert.FailedTargets} Ablageorte waren nicht erreichbar.",
            _ => "Der Lauf ist fehlgeschlagen.",
        };
        var text = alert.Overdue
            ? $"Eine Sicherung hätte längst wieder laufen sollen. Letzter Lauf: {when}.\n\n"
              + "Vermutlich läuft der Backup-Dienst nicht mehr oder der Server ist aus."
            : $"Eine Sicherung ist am {when} fehlgeschlagen. {reason}";
        if (alert.AffectedJobs > 1) text += $"\n\nBetroffen sind {alert.AffectedJobs} Sicherungsaufträge.";
        var hint = _source is ServerDataSource { IsAdmin: true }
            ? "\n\nEinzelheiten zeigt der Verlauf in der Weboberfläche des Dienstes (auf dem Server: itdesk-backup-service --open)."
            : "\n\nSag bitte einem Administrator Bescheid.";
        await ShowDialogAsync(new ConfirmDialogViewModel(alert.Overdue ? "Sicherung überfällig" : "Sicherung fehlgeschlagen",
            text + hint, "Verstanden", danger: false, Controls.Icons.ShieldError) { CancelText = "Schließen" });
    });

    [RelayCommand]
    private async Task CreateBackup()
    {
        if (Host is null || _source is not { } source) return;
        if (source is ServerDataSource { CanBackup: false })
        {
            StatusText = BackupToolTip;
            return;
        }
        var suggested = $"IT-Desk-Sicherung {SafeFileName(source.DisplayName)} {DateTime.Now:yyyy-MM-dd}{ItDeskFile.Extension}";
        var path = await Host.PickSaveFileAsync(suggested);
        if (path is null) return;
        if (!path.EndsWith(ItDeskFile.Extension, StringComparison.OrdinalIgnoreCase)) path += ItDeskFile.Extension;
        if (string.Equals(Path.GetFullPath(path), SafeFullPath(source.Location), StringComparison.OrdinalIgnoreCase))
        {
            StatusText = "Die Sicherung kann nicht die geöffnete Datei selbst sein – bitte einen anderen Namen wählen.";
            return;
        }

        var dlg = PasswordDialogViewModel.ForBackup(path);
        if (!await ShowDialogAsync(dlg)) return;
        // Erst protokollieren, dann sichern: Ohne Eintrag im Protokoll keine Sicherung.
        if (source is ServerDataSource team && !await LogTeamBackupAsync(team, "backup")) return;

        var teamSource = source as ServerDataSource;
        try
        {
            // Über eine eigene temporäre Datei, siehe BackupFileWriter.
            var result = await BackupFileWriter.WriteAsync(source, path, dlg.Password, new Progress<string>(s => StatusText = $"Sicherung: {s}"));
            var logged = teamSource is null ? "" : await LogTeamBackupResultAsync(teamSource, "backup", ok: true);
            StatusText = $"Sicherung erstellt: {Path.GetFileName(path)} – {Describe(result)}."
                + (source is ServerDataSource { IsAdmin: false } ? " Enthalten ist, was du sehen darfst." : "") + logged;
        }
        catch (Exception ex)
        {
            var logged = teamSource is null ? "" : await LogTeamBackupResultAsync(teamSource, "backup", ok: false);
            StatusText = $"Sicherung fehlgeschlagen: {ex.Message}{logged}";
        }
    }

    [RelayCommand]
    private async Task RestoreBackup()
    {
        if (Host is null || _source is not { } target) return;
        if (target is ServerDataSource { CanEdit: false })
        {
            StatusText = "Zum Einspielen brauchst du Schreibrechte in dieser Datenquelle.";
            return;
        }
        var path = await Host.PickOpenFileAsync();
        if (path is null) return;
        if (string.Equals(Path.GetFullPath(path), SafeFullPath(target.Location), StringComparison.OrdinalIgnoreCase))
        {
            StatusText = "Das ist die geöffnete Datei selbst.";
            return;
        }
        var hasData = (await target.GetFoldersAsync()).Count > 0 || (await target.GetEntriesAsync()).Count > 0
            || (await target.GetSshKeysAsync()).Count > 0;

        ItDeskFile? backup = null;
        var dlg = PasswordDialogViewModel.ForRestore(path, async pw =>
        {
            try
            {
                backup = await ItDeskFile.OpenAsync(path, pw);
                return null;
            }
            catch (WrongPasswordException)
            {
                return "Das Passwort ist falsch.";
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        });
        if (!await ShowDialogAsync(dlg) || backup is null)
        {
            if (backup is not null) await backup.DisposeAsync();
            return;
        }

        await using (backup)
        {
            // Nicht leer: Fortsetzen nur, wenn dieser Rechner ein unterbrochenes Einspielen genau dieser Sicherung in genau
            // dieses Ziel vermerkt hat – und das Ziel nichts anderes enthält. Sonst bleibt es beim Nein.
            var fingerprint = await DataSourceBackup.FingerprintAsync(backup);
            var resume = false;
            if (hasData)
            {
                var pending = RestoreJournal.IsPending(_settings.PendingRestores, fingerprint, target.Location, DateTimeOffset.UtcNow);
                if (!pending || !await DataSourceBackup.IsPartialRestoreAsync(backup, target))
                {
                    await ShowDialogAsync(new ConfirmDialogViewModel("Sicherung einspielen",
                        $"„{target.DisplayName}“ enthält schon Einträge. Eine Sicherung lässt sich nur in eine leere Datenquelle einspielen, " +
                        "damit nichts überschrieben oder doppelt angelegt wird.\n\nTipp: Eine Sicherung ist eine normale IT-Desk-Datei – du " +
                        "kannst sie auch über Datenquelle → Hinzufügen → Lokale Datei öffnen.", "Verstanden", danger: false));
                    return;
                }
                if (!await ShowDialogAsync(new ConfirmDialogViewModel("Einspielen fortsetzen?",
                        $"Das Einspielen dieser Sicherung in „{target.DisplayName}“ wurde unterbrochen.\n\n" +
                        "Fortsetzen ergänzt nur, was noch fehlt. Bereits Eingespieltes bleibt, wie es ist – auch wenn es inzwischen " +
                        "jemand geändert hat. Was inzwischen gelöscht wurde, kommt nicht zurück.", "Fortsetzen", danger: false)))
                    return;
                resume = true;
            }

            var team = target as ServerDataSource;
            if (team is not null && !await LogTeamBackupAsync(team, "restore")) return;
            // Vermerk vor dem ersten Schreiben: Bricht es ab, lässt sich genau diese Sicherung hier fortsetzen.
            RestoreJournal.Begin(_settings.PendingRestores, fingerprint, target.Location, DateTimeOffset.UtcNow);
            _settings.Save();
            try
            {
                var progress = new Progress<string>(s => StatusText = $"Einspielen: {s}");
                var result = resume
                    ? await DataSourceBackup.ResumeAsync(backup, target, progress)
                    : await DataSourceBackup.CopyAsync(backup, target, progress);
                RestoreJournal.Complete(_settings.PendingRestores, fingerprint, target.Location);
                _settings.Save();
                var logged = team is null ? "" : await LogTeamBackupResultAsync(team, "restore", ok: true);
                await ReloadFromSourceAsync();
                StatusText = $"Sicherung eingespielt: {Describe(result)}."
                    + (result.Skipped > 0 ? $" {result.Skipped} inzwischen gelöschte oder geänderte Teile nicht zurückgeholt." : "") + logged;
            }
            catch (Exception ex)
            {
                // Eine Datei verwirft alles (Transaktion) – dort gibt es nichts fortzusetzen.
                if (target is IBatchWrites)
                {
                    RestoreJournal.Complete(_settings.PendingRestores, fingerprint, target.Location);
                    _settings.Save();
                }
                var logged = team is null ? "" : await LogTeamBackupResultAsync(team, "restore", ok: false);
                await ReloadFromSourceAsync();
                StatusText = (target is IBatchWrites
                    ? $"Einspielen fehlgeschlagen, nichts übernommen: {ex.Message}"
                    : $"Einspielen unterbrochen: {ex.Message} Spiel dieselbe Sicherung noch einmal ein, um fortzusetzen.") + logged;
            }
        }
    }

    private static string Describe(BackupResult r) =>
        $"{r.Entries} Sitzungen, {r.Folders} Ordner, {r.SshKeys} SSH-Schlüssel, {r.Attachments} Anhänge, {r.HighlightSets} Regelsets";

    private static string SafeFileName(string name) =>
        string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();

    private static string SafeFullPath(string location)
    {
        try { return Path.GetFullPath(location); }
        catch (Exception) { return location; } // Server: kein Dateipfad
    }
}
