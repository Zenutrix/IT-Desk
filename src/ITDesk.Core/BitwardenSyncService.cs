namespace ITDesk.Core;

/// <summary>Ein Passwortmanager, in den IT-Desk schreibt (umgesetzt mit der Bitwarden-CLI; in Tests ein Tresor im Speicher).</summary>
public interface IPasswordVault
{
    Task SyncAsync(CancellationToken ct);
    Task<string> EnsureFolderAsync(string name, CancellationToken ct);

    /// <summary>Alle von IT-Desk angelegten Logins, in jedem Ordner.</summary>
    Task<List<VaultLogin>> ListLoginsAsync(CancellationToken ct);
    Task CreateAsync(VaultLogin login, string folderId, CancellationToken ct);
    Task EditAsync(VaultLogin login, string folderId, CancellationToken ct);

    /// <summary>In den Papierkorb.</summary>
    Task DeleteAsync(string id, CancellationToken ct);
}

/// <summary>Was abgeglichen werden soll: eine Momentaufnahme der Sitzungen und wie ihre Geheimnisse gelesen werden.</summary>
public sealed record VaultSyncRequest(
    IReadOnlyList<Entry> Entries,
    Func<Guid, CancellationToken, Task<string?>> ReadPassword,
    Func<Guid, CancellationToken, Task<string?>> ReadOtp,
    string SourceKey,
    string FolderName,
    bool WebOnly);

public enum VaultSyncOutcome
{
    /// <summary>Alles übertragen.</summary>
    Done,
    /// <summary>Im Hintergrund angehalten: Der Abgleich hätte (fast) alle Logins gelöscht.</summary>
    HeldBack,
    /// <summary>Die Rückfrage zum Löschen wurde abgelehnt; nichts geändert.</summary>
    Declined,
}

public sealed record VaultSyncResult(VaultSyncOutcome Outcome, SyncPlan Plan, int Wanted);

/// <summary>
/// Ablauf des Abgleichs mit dem Passwortmanager, unabhängig von der Oberfläche:
/// <list type="number">
/// <item>Tresor auffrischen, IT-Desk-Logins lesen, gewünschten Stand aus den Sitzungen bilden. Ist ein Passwort oder Einmalcode
/// nicht lesbar, bricht er ab, bevor etwas geschrieben wird.</item>
/// <item>Würde er (fast) alles löschen, hält er an: ohne <c>confirmDeletes</c> (im Hintergrund) immer, sonst nach Rückfrage.</item>
/// <item>Schreiben in der Reihenfolge Anlegen, Ändern, Löschen; vor jeder Operation wird der Abbruch geprüft (Sperren, Schließen,
/// Deaktivieren, Wechsel der Datenquelle). Ein abgebrochener Lauf hinterlässt höchstens fehlende, veraltete oder doppelte Logins –
/// der nächste Lauf plant aus dem tatsächlichen Tresor-Stand neu und stellt den richtigen Stand wieder her.</item>
/// </list>
/// </summary>
public sealed class BitwardenSyncService(IPasswordVault vault)
{
    public async Task<VaultSyncResult> RunAsync(VaultSyncRequest request, Func<SyncPlan, Task<bool>>? confirmDeletes,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await vault.SyncAsync(ct);
        var folderId = await vault.EnsureFolderAsync(string.IsNullOrWhiteSpace(request.FolderName) ? "IT-Desk" : request.FolderName.Trim(), ct);
        var existing = await vault.ListLoginsAsync(ct);

        var wanted = new List<VaultLogin>();
        foreach (var e in request.Entries.Where(e => PasswordManagerSync.InScope(e, request.WebOnly)))
        {
            ct.ThrowIfCancellationRequested();
            var password = e.HasPassword ? await request.ReadPassword(e.Id, ct) : null;
            var totp = e.HasOtp ? await request.ReadOtp(e.Id, ct) : null;
            // Nicht lesbar heißt abbrechen – sonst stünde im Passwortmanager danach ein leeres Passwort.
            if ((e.HasPassword && password is null) || (e.HasOtp && totp is null))
                throw new InvalidOperationException($"Die Zugangsdaten von „{e.Name}“ ließen sich nicht lesen. Nichts geändert.");
            var user = e.Type != ConnectionType.Web && !string.IsNullOrWhiteSpace(e.Domain) && !string.IsNullOrWhiteSpace(e.Username)
                && !e.Username.Contains('\\') && !e.Username.Contains('@')
                ? $"{e.Domain}\\{e.Username}" : e.Username;
            wanted.Add(new VaultLogin(null, e.Name, user, password, PasswordManagerSync.UriFor(e), BitwardenJson.ManagedNote, totp,
                e.Id.ToString(), request.SourceKey));
        }

        var plan = PasswordManagerSync.Plan(wanted, existing, request.SourceKey);
        if (plan.LooksLikeMassDelete)
        {
            if (confirmDeletes is null) return new VaultSyncResult(VaultSyncOutcome.HeldBack, plan, wanted.Count);
            if (!await confirmDeletes(plan)) return new VaultSyncResult(VaultSyncOutcome.Declined, plan, wanted.Count);
        }

        var total = plan.Create.Count + plan.Update.Count + plan.Delete.Count;
        var done = 0;
        void Step()
        {
            if (++done % 5 == 0 || done == total) progress?.Report($"{done} von {total} Änderungen übertragen …");
        }
        foreach (var l in plan.Create)
        {
            ct.ThrowIfCancellationRequested();
            await vault.CreateAsync(l, folderId, ct);
            Step();
        }
        foreach (var l in plan.Update)
        {
            ct.ThrowIfCancellationRequested();
            await vault.EditAsync(l, folderId, ct);
            Step();
        }
        foreach (var id in plan.Delete)
        {
            ct.ThrowIfCancellationRequested();
            await vault.DeleteAsync(id, ct);
            Step();
        }
        return new VaultSyncResult(VaultSyncOutcome.Done, plan, wanted.Count);
    }
}

/// <summary>
/// Wann ein automatischer Abgleich läuft: nur wenn sich der Stand (Stempel der Sitzungen) seit dem letzten erfolgreichen Lauf
/// geändert hat und gerade keiner läuft. Änderungen während eines Laufs werden danach genau einmal nachgezogen. Nach einem
/// Fehler oder Abbruch startet nichts von selbst (keine Schleife), der nächste Anlass läuft aber wieder.
/// </summary>
public sealed class SyncSchedule
{
    private string? _done;
    private bool _running;

    public bool IsRunning => _running;

    public bool ShouldRun(string stamp) => !_running && stamp != _done;

    public void Started() => _running = true;

    /// <summary>Lauf beendet. Rückgabe: sofort noch einmal abgleichen (es hat sich währenddessen etwas geändert).</summary>
    public bool Finished(bool ok, string startedWith, string now)
    {
        _running = false;
        _done = ok ? startedWith : null;
        return ok && now != startedWith;
    }

    /// <summary>Datenquelle gewechselt oder Einstellungen geändert: der nächste Anlass gleicht wieder ab.</summary>
    public void Reset() => _done = null;
}
