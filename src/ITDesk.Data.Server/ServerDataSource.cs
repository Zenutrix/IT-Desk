using System.Data;
using System.Data.Common;
using ITDesk.Core;
using ITDesk.Crypto;
using ITDesk.Data.Common;

namespace ITDesk.Data.Server;

/// <summary>
/// Team-Datenquelle auf einem Datenbankserver (PostgreSQL oder SQL Server). Alle Inhalte werden im Client
/// Ende-zu-Ende verschlüsselt (gleiches Datensatzformat wie die <c>.itdesk</c>-Datei); der Server sieht nur IDs,
/// Ordnerstruktur, Versionen und Zeitstempel. Datenbankspezifisches steckt in <see cref="ServerBackend"/>.
/// <list type="bullet">
/// <item>Anmeldung mit eigenem Datenbank-Login; dasselbe Passwort schützt den privaten Schlüssel des Benutzers.</item>
/// <item>Rechte über Rollen (Nur lesen / Bearbeiten / Administrator) und Row-Level-Security auf dem Server.</item>
/// <item>Lokaler, verschlüsselter Cache: Lesen kommt immer aus dem Cache, Änderungen gehen zuerst dorthin und werden
///   sofort (online) bzw. nach dem Wiederverbinden (offline) zum Server übertragen.</item>
/// <item>Gleichzeitige Änderungen werden über Versionsnummern erkannt. Online: <see cref="ConflictException"/>.
///   Offline gemachte Sitzungs-Änderungen landen bei einem Konflikt als Kopie neben der Server-Fassung (<see cref="Notice"/>).</item>
/// <item>Änderungen anderer kommen sofort an (<see cref="RemoteChanged"/>).</item>
/// <item>Beim Entfernen eines Benutzers wird der Team-Schlüssel gewechselt und alles neu verschlüsselt.</item>
/// </list>
/// </summary>
public sealed class ServerDataSource : IDataSource, IDeferredSync
{
    /// <summary>Version des laufenden Programms; wird von der App beim Start gesetzt (für die Versionssperre).</summary>
    public static string? ClientVersion { get; set; }

    /// <summary>
    /// Nur für Tests: verhält sich wie eine IT-Desk-Version vor den quantensicheren Verfahren (klassische Schlüssel, kein
    /// Aufrüsten). Gilt nur im aktuellen asynchronen Ablauf, damit parallel laufende Tests sich nicht beeinflussen.
    /// </summary>
    internal static readonly AsyncLocal<bool> LegacyClientForTests = new();

    private static bool Legacy => LegacyClientForTests.Value;

    private static UserKeyMaterial NewUserKeys(string password) =>
        Legacy ? TeamCrypto.CreateLegacyUserKeys(password) : TeamCrypto.CreateUserKeys(password);

    private const string CheckText = "itdesk-team-vault-check";
    private static string CheckPurpose(int generation) => $"vault-check:{generation}";

    private readonly SemaphoreSlim _gate = new(1, 1);   // Server-Vorgänge (Abgleich, Verwaltung) nacheinander
    private readonly Lock _cacheLock = new();           // Cache, Codec und Schlüsselwechsel
    private readonly LocalCache _cache;
    private readonly UserPrivateKey _userKey;
    private readonly CancellationTokenSource _cts = new();
    private readonly Timer _debounce;
    private readonly List<string> _noticeBacklog = [];
    private readonly ServerBackend _db;
    private Vault _vault;
    private RecordCodec _codec;
    private int _keyGeneration;
    private UserKeyMaterial _material;
    private byte[] _wrappedVault;
    private byte[] _check;
    private Task? _listener;
    private CancellationTokenSource? _listenCts;
    /// <summary>Vom Benutzer gewählt: bewusst offline arbeiten, keine Verbindung zum Server aufbauen.</summary>
    private volatile bool _workOffline;
    private DataSourceState _state;
    private int _syncQueued;
    private int _deferrals; // > 0: Änderungen nur vormerken, nicht einzeln senden (IDeferredSync)
    private string? _lastMarker; // pro Instanz: eine zweite Instanz mit derselben lokalen Kopie hat ihren eigenen Stand
    private HashSet<Guid> _readOnlyFolders;  // Ordnerberechtigung „nur lesen“ (Aufrufer hält _cacheLock)
    private bool _forceFull;                 // Sichtbarkeit hat sich geändert (z. B. Rolle) → nächster Abruf vollständig
    private string? _lastNotice;
    private bool _disposed;
    private AdminHistory? _admins;           // zuletzt geprüftes Administrator-Log (null: offline oder noch keines)
    private volatile ClientTooOldException? _outdated; // Programm für die Datenbank zu alt: lokale Kopie nur lesbar
    private AdminHistory? _pendingAdmins;    // in der laufenden Transaktion geändert; gilt erst nach dem Commit

    private ServerDataSource(ServerBackend db, LocalCache cache, UserPrivateKey userKey, Vault vault, CachedKeys keys, AdminHistory? admins, DataSourceState state)
    {
        _admins = admins;
        Profile = db.Profile;
        _db = db;
        _cache = cache;
        _userKey = userKey;
        _vault = vault;
        _codec = new RecordCodec(vault, Profile.Username);
        _keyGeneration = keys.KeyGeneration;
        _material = keys.Material;
        _wrappedVault = keys.VaultKey;
        _check = keys.Check;
        _state = state;
        _lastMarker = cache.SyncMarker;
        _readOnlyFolders = cache.ReadOnlyFolders;
        Role = keys.Role;
        UserDisplayName = keys.DisplayName;
        MustChangePassword = keys.MustChangePassword;
        _debounce = new Timer(_ => KickSync(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public ServerProfile Profile { get; }
    public string DisplayName => Profile.DisplayName;
    public string Location => Profile.ToLocation();
    public string Login => Profile.Username;
    public string? UserDisplayName { get; private set; }

    /// <summary>Rolle des angemeldeten Benutzers (wird bei jedem Abgleich aktualisiert, falls ein Admin sie ändert).</summary>
    public ServerRole Role { get; private set; }
    public bool CanEdit => Role != ServerRole.ReadOnly && _outdated is null;

    /// <summary>
    /// Gesetzt, wenn die Datenbank eine neuere IT-Desk-Version verlangt. Dann ist die lokale Kopie geöffnet, aber nur lesbar:
    /// Nichts wird geändert oder übertragen, bis IT-Desk aktualisiert ist. Vorgemerkte Änderungen bleiben für danach erhalten.
    /// </summary>
    public ClientTooOldException? OutdatedClient => _outdated;
    public bool IsAdmin => Role == ServerRole.Admin;

    /// <summary>
    /// Administrator, der im geprüften Administrator-Log steht: nur er darf Benutzerschlüssel bestätigen, Benutzer anlegen,
    /// zurücksetzen, befördern oder entfernen und den Team-Schlüssel wechseln.
    /// </summary>
    public bool IsConfirmedAdmin => IsAdmin && _admins?.Current.IsAdmin(Login) == true;

    /// <summary>Fingerabdruck des eigenen Signaturschlüssels (zum Vorlesen beim Befördern zum Administrator).</summary>
    public string? OwnFingerprint => _material.SigningPublicKey is { } key ? SigningFingerprint.Of(key) : null;

    /// <summary>Erstanmeldung mit vom Admin vergebenem Passwort: der Benutzer soll ein eigenes setzen.</summary>
    public bool MustChangePassword { get; private set; }

    public DataSourceState State => _state;

    /// <summary>Der Benutzer arbeitet bewusst offline (siehe <see cref="SetWorkOfflineAsync"/>).</summary>
    public bool IsWorkingOffline => _workOffline;

    private void StartListener()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _listenCts = cts;
        _listener = Task.Run(() => ListenLoopAsync(cts.Token));
    }

    /// <summary>
    /// Bewusst offline arbeiten bzw. wieder verbinden. Offline gelten nur die lokale Kopie und vorgemerkte Änderungen; beim
    /// Zurückschalten werden sie übertragen (Konflikte landen wie sonst als Kopie neben der Server-Fassung).
    /// </summary>
    public async Task SetWorkOfflineAsync(bool offline)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (offline == _workOffline) return;
        _workOffline = offline;
        if (offline)
        {
            if (Interlocked.Exchange(ref _listenCts, null) is { } cts)
            {
                await cts.CancelAsync();
                if (_listener is { } l)
                {
                    try { await l; }
                    catch { /* abgebrochen */ }
                }
                cts.Dispose();
            }
            SetState(DataSourceState.Offline);
        }
        else if (_outdated is null && !_disposed)
            StartListener(); // verbindet, überträgt Vorgemerktes und holt Verpasstes
        StateChanged?.Invoke();
    }

    /// <summary>Wie lange die Vorab-Prüfung auf eine TCP-Antwort wartet (ein Handshake braucht selbst über VPN selten 1 s).</summary>
    private static readonly TimeSpan FastProbeTimeout = TimeSpan.FromSeconds(3);

    private sealed class ServerUnreachableException() : Exception("Der Server antwortet nicht.");

    // ───────────── Offline-Richtlinie ─────────────

    private const string OfflineSealPurpose = "offline-seal";

    /// <summary>Nur für Tests: Uhrzeit vorgeben (gilt für den aktuellen asynchronen Ablauf).</summary>
    internal static readonly AsyncLocal<DateTimeOffset?> TestNow = new();
    private static DateTimeOffset UtcNow => TestNow.Value ?? DateTimeOffset.UtcNow;
    private int? _maxOfflineDays;

    /// <summary>Höchstalter der Offline-Kopie in Tagen laut Server (Stand des letzten Abgleichs); <c>null</c> = unbegrenzt.</summary>
    public int? MaxOfflineDays => _maxOfflineDays;

    private bool _allowPasswordManager;

    /// <summary>
    /// Darf IT-Desk Zugangsdaten dieser Team-Datenbank in einen privaten Passwortmanager übertragen? Standard nein: Sonst
    /// landeten Team-Passwörter in Tresoren, die weder Ordnerrechte noch Offline-Richtlinie oder Entfernen erreichen.
    /// Stand des letzten Abgleichs; ohne Verbindung geöffnet: nein.
    /// </summary>
    public bool AllowsPasswordManager => _allowPasswordManager;

    /// <summary>Abgleich mit Passwortmanagern erlauben oder verbieten (nur Administratoren, wird protokolliert).</summary>
    public async Task SetAllowPasswordManagerAsync(bool allow, CancellationToken ct = default)
    {
        RequireAdmin();
        await RunAsync(Mode.Write, async (conn, tx) =>
        {
            await using var cmd = ServerBackend.Command(conn, tx, _db.SetPasswordManagerPolicySql);
            ServerBackend.Add(cmd, "allow", allow, DbType.Boolean);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
        _allowPasswordManager = allow;
    }

    /// <summary>
    /// Öffnet die Kopie ohne Verbindung nur, solange die Richtlinie es erlaubt. Abgelaufen (oder Siegel manipuliert): Kopie löschen
    /// – so hat z. B. ein ausgeschiedener Mitarbeiter mit Laptop nach Ablauf keinen Zugriff mehr. Liegen noch nicht übertragene
    /// Änderungen darin, bleibt sie nur gesperrt (verschlüsselt, ohne Verbindung nicht zu öffnen): Ein Server, der beim Start nur
    /// kurz nicht antwortet, darf keine Arbeit vernichten. Beim nächsten Verbinden werden sie übertragen.
    /// </summary>
    private static void EnforceOfflinePolicy(LocalCache cache, Vault vault)
    {
        if (cache.OfflineSeal is not { } seal) return; // ältere Kopie ohne Richtlinie
        DateTimeOffset lastOnline;
        int? days;
        try
        {
            var parts = vault.DecryptString(seal, OfflineSealPurpose).Split('|');
            lastOnline = DateTimeOffset.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture);
            days = parts[1].Length == 0 ? null : int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is InvalidDataSourceException or FormatException or IndexOutOfRangeException)
        {
            days = 0;
            lastOnline = DateTimeOffset.MinValue;
        }
        if (days is not { } max) return;
        var now = UtcNow;
        // Uhr zurückgestellt (Zeitpunkt in der Zukunft) zählt wie abgelaufen.
        if (lastOnline > now.AddMinutes(10) || now - lastOnline > TimeSpan.FromDays(max))
        {
            if (cache.PendingCount is var unsent and > 0) throw new OfflineCopyExpiredException(max, unsent);
            cache.Clear();
            throw new OfflineCopyExpiredException(max);
        }
    }

    private void SealOffline()
    {
        var text = $"{UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)}|{_maxOfflineDays?.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        _cache.OfflineSeal = _vault.EncryptString(text, OfflineSealPurpose);
    }

    /// <summary>Höchstalter der Offline-Kopien für alle Benutzer setzen (nur Administratoren, wird protokolliert).</summary>
    public async Task SetMaxOfflineDaysAsync(int? days, CancellationToken ct = default)
    {
        RequireAdmin();
        if (days is < 1 or > 3650) throw new ArgumentException("Erlaubt sind 1 bis 3650 Tage – oder unbegrenzt.");
        await RunAsync(Mode.Write, async (conn, tx) =>
        {
            await using var cmd = ServerBackend.Command(conn, tx, _db.SetOfflinePolicySql);
            var p = cmd.CreateParameter();
            p.ParameterName = "days";
            p.DbType = DbType.Int32;
            p.Value = days is { } d ? d : DBNull.Value;
            cmd.Parameters.Add(p);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
        _maxOfflineDays = days;
        lock (_cacheLock) if (!_disposed) SealOffline();
    }

    // ───────────── Sicherungen ─────────────

    /// <summary>Darf dieser Benutzer gerade eine Sicherung ziehen oder einspielen? (Administrator und online verbunden.)</summary>
    public bool CanBackup => IsAdmin && _state == DataSourceState.Online && !_workOffline && _outdated is null;

    /// <summary>
    /// Protokolliert eine Sicherung („backup“) oder ein Einspielen („restore“), bevor sie beginnt. Nur Administratoren, nur
    /// online: Ohne Protokolleintrag keine Sicherung. Andere Administratoren werden beim nächsten Abgleich darauf hingewiesen.
    /// </summary>
    public async Task LogBackupAsync(string kind, CancellationToken ct = default)
    {
        if (kind is not ("backup" or "restore")) throw new ArgumentException("Unbekannte Art der Sicherung.", nameof(kind));
        RequireAdmin();
        ThrowIfWorkingOffline();
        if (_state != DataSourceState.Online)
            throw new DataSourceException("Sicherungen gehen nur mit Verbindung zum Server, damit sie protokolliert werden.");
        await RunAsync(Mode.Write, async (conn, tx) =>
        {
            await using var cmd = ServerBackend.Command(conn, tx, _db.LogBackupSql);
            ServerBackend.Add(cmd, "kind", kind, DbType.String);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    /// <summary>Bereich im Protokoll für den Ausgang von Sicherungen (getrennt von „backups“, siehe Migration).</summary>
    public const string BackupResultsTable = "backup_results";

    /// <summary>
    /// Ausgang einer Sicherung oder eines Einspielens nach <see cref="LogBackupAsync"/> festhalten. Braucht die Verbindung;
    /// bricht sie gerade dabei ab, fehlt nur dieser Eintrag – der Eintrag davor steht schon.
    /// </summary>
    public async Task LogBackupResultAsync(string kind, bool ok, CancellationToken ct = default)
    {
        if (kind is not ("backup" or "restore")) throw new ArgumentException("Unbekannte Art der Sicherung.", nameof(kind));
        RequireAdmin();
        ThrowIfWorkingOffline();
        await RunAsync(Mode.Write, async (conn, tx) =>
        {
            await using var cmd = ServerBackend.Command(conn, tx, _db.LogBackupResultSql);
            ServerBackend.Add(cmd, "kind", kind, DbType.String);
            ServerBackend.Add(cmd, "ok", ok, DbType.Boolean);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    /// <summary>Sicherungen anderer, die ein Administrator noch nicht gesehen hat (beim Abgleich ermittelt).</summary>
    public event Action<IReadOnlyList<BackupAlert>>? BackupAlerts;

    /// <summary>Problem des Backup-Dienstes (alle Benutzer, jedes nur einmal).</summary>
    public event Action<BackupServiceAlert>? BackupServiceAlert;

    /// <summary>So lange darf ein geplanter Lauf überfällig sein, bevor IT-Desk warnt.</summary>
    private static readonly TimeSpan BackupOverdueGrace = TimeSpan.FromHours(6);

    /// <summary>Aufträge, von denen so lange nichts kam, gelten als gelöscht und werden nicht mehr gemeldet.</summary>
    private static readonly TimeSpan BackupJobForgotten = TimeSpan.FromDays(30);

    /// <summary>
    /// Je Auftrag die neueste Meldung des Backup-Dienstes (sonst verdeckte ein Erfolg von Auftrag B den Fehlschlag von A).
    /// Ergebnis: das neueste Problem samt Zahl der betroffenen Aufträge; null, wenn alles in Ordnung ist.
    /// </summary>
    private static async Task<BackupServiceAlert?> ReadBackupServiceAsync(DbConnection conn, DbTransaction tx, DateTimeOffset now, CancellationToken ct)
    {
        await using var cmd = ServerBackend.Command(conn, tx,
            "SELECT id, at, ok, problem, failed_targets, next_due FROM itdesk.backup_status " +
            "WHERE id IN (SELECT MAX(id) FROM itdesk.backup_status GROUP BY job)");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var problems = new List<BackupServiceAlert>();
        while (await r.ReadAsync(ct))
        {
            var at = r.GetFieldValue<DateTimeOffset>(1);
            if (now - at > BackupJobForgotten) continue;
            var alert = new BackupServiceAlert(r.GetInt64(0), at, BackupStatusReport.Parse(r.GetString(3)), r.GetInt32(4), Overdue: false);
            if (!r.GetBoolean(2)) problems.Add(alert);
            else if (!r.IsDBNull(5) && now > r.GetFieldValue<DateTimeOffset>(5) + BackupOverdueGrace) problems.Add(alert with { Overdue = true });
        }
        if (problems.Count == 0) return null;
        return problems.MaxBy(p => p.Id)! with { AffectedJobs = problems.Count };
    }

    private long _backupSeenMax;

    private static async Task<(int? MaxOfflineDays, bool AllowPasswordManager)> ReadPolicyAsync(DbConnection conn, DbTransaction tx, CancellationToken ct)
    {
        await using var cmd = ServerBackend.Command(conn, tx, "SELECT max_offline_days, allow_password_manager FROM itdesk.policy WHERE id = 1");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return (null, false);
        return (r.IsDBNull(0) ? null : r.GetInt32(0), r.GetBoolean(1));
    }

    /// <summary>Sicherungen anderer seit dem letzten Hinweis. Beim allerersten Mal auf diesem Gerät: die der letzten 7 Tage.</summary>
    private async Task<List<BackupAlert>> ReadBackupAlertsAsync(DbConnection conn, DbTransaction tx, CancellationToken ct)
    {
        long? seen;
        lock (_cacheLock) seen = _cache.BackupSeen;
        var list = new List<BackupAlert>();
        await using (var cmd = ServerBackend.Command(conn, tx,
            "SELECT id, at, login, item FROM itdesk.audit WHERE tbl = @t AND login <> @me AND " + (seen is null ? "at > @since" : "id > @seen") + " ORDER BY id"))
        {
            ServerBackend.Add(cmd, "t", "backups", DbType.String);
            ServerBackend.Add(cmd, "me", Login, DbType.String);
            if (seen is { } s) ServerBackend.Add(cmd, "seen", s, DbType.Int64);
            else ServerBackend.Add(cmd, "since", DateTimeOffset.UtcNow.AddDays(-7), DbType.DateTimeOffset);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(new BackupAlert(r.GetInt64(0), r.GetFieldValue<DateTimeOffset>(1), r.GetString(2), r.GetString(3) == "restore"));
        }
        if (seen is null)
            _backupSeenMax = await ServerBackend.ScalarAsync<long>(conn, tx, "SELECT COALESCE(MAX(id), 0) FROM itdesk.audit", ct);
        return list;
    }

    private void ThrowIfWorkingOffline()
    {
        if (_workOffline) throw new DataSourceException("Du arbeitest gerade offline. Schalte wieder online, um das zu tun.");
    }

    public int PendingChanges
    {
        get
        {
            lock (_cacheLock) return _disposed ? 0 : _cache.PendingCount;
        }
    }

    public event Action? StateChanged;
    public event Action? RemoteChanged;

    /// <summary>Hinweis für den Benutzer aus dem Hintergrund-Abgleich (z. B. Konflikt-Kopie angelegt). Beliebiger Thread.</summary>
    public event Action<string>? Notice;

    /// <summary>Hinweise, die vor dem Abonnieren von <see cref="Notice"/> entstanden sind (z. B. beim Öffnen).</summary>
    public IReadOnlyList<string> TakeNotices()
    {
        lock (_noticeBacklog)
        {
            var list = _noticeBacklog.ToList();
            _noticeBacklog.Clear();
            return list;
        }
    }

    // ───────────────────────────── Verbinden ─────────────────────────────

    /// <summary>
    /// Verbindet mit dem Server und entsperrt den Team-Tresor. Ist die Datenbank frisch eingerichtet und der Benutzer
    /// Administrator, wird dabei der Team-Schlüssel erzeugt. Ist der Server nicht erreichbar, wird – falls vorhanden –
    /// die lokale Kopie geöffnet (Zustand <see cref="DataSourceState.Offline"/>). Wirft <see cref="ServerNotSetUpException"/>,
    /// wenn IT-Desk dort noch nicht eingerichtet ist, und <see cref="WrongPasswordException"/> bei falschem Passwort.
    /// </summary>
    /// <param name="allowLegacyLogin">
    /// Nur nach ausdrücklicher Bestätigung des Benutzers: Lehnt der Server das abgeleitete Login ab, einmal mit dem Passwort selbst
    /// anmelden (Konto aus einer älteren Version) und das Login umstellen. Ohne Bestätigung wirft die Anmeldung
    /// <see cref="LegacyLoginException"/>. Hat sich das Konto auf diesem Rechner schon abgeleitet angemeldet, gibt es den Weg nie.
    /// </param>
    /// <param name="confirmedUsers">
    /// Nur nach ausdrücklicher Bestätigung durch den Administrator: Benutzer aus <see cref="StartTrustRequiredException.Logins"/>,
    /// deren Schlüssel beim Übergang einer älteren Datenbank bestätigt werden dürfen.
    /// </param>
    public static async Task<ServerDataSource> OpenAsync(ServerProfile profile, string password, CancellationToken ct = default, bool allowLegacyLogin = false,
        IReadOnlyCollection<string>? confirmedUsers = null)
    {
        if (!ServerProfile.IsValidLogin(profile.Username))
            throw new ArgumentException("Ungültiger Benutzername (nur Kleinbuchstaben, Ziffern, Punkt, Bindestrich, Unterstrich).");

        var appName = $"IT-Desk {ClientVersion ?? "dev"} {Guid.NewGuid():N}";
        if (appName.Length > 60) appName = appName[..60];
        // Die Datenbank sieht nur das abgeleitete Login-Passwort, nie das Passwort, das den privaten Schlüssel schützt.
        var dbPassword = await Task.Run(() => DbCredential.Derive(password, profile.Username), ct);
        var db = ServerProviders.For(profile.Kind).CreateBackend(profile, dbPassword, appName);
        LocalCache? cache = null;
        UserPrivateKey? userKey = null;
        Vault? vault = null;
        ServerDataSource? source = null;
        try
        {
            cache = LocalCache.Open(profile);
            CachedKeys keys;
            AdminHistory? admins = null;
            var state = DataSourceState.Online;
            string? migrationFailed = null;
            ClientTooOldException? outdated = null;
            try
            {
                try
                {
                    // Mit lokaler Kopie: erst kurz prüfen, ob der Server überhaupt antwortet. Sonst warten wir bei
                    // abgeschaltetem VPN die volle Verbindungs-Zeitüberschreitung, bevor die Kopie aufgeht.
                    if (cache.ReadKeys() is not null && !await ServerReachability.ProbeAsync(profile.Host, profile.Port, FastProbeTimeout, ct))
                        throw new ServerUnreachableException();
                    (userKey, vault, keys, admins) = await ConnectAsync(db, password, cache, confirmedUsers, ct);
                    cache.LoginMigrated = true;
                }
                catch (Exception ex) when (db.IsLoginRejected(ex))
                {
                    // Nie still auf das Passwort selbst zurückfallen: Ein Datenbankbetreiber müsste die Anmeldung sonst nur
                    // ablehnen, um das Passwort zu bekommen, das den privaten Schlüssel schützt.
                    if (cache.LoginMigrated) throw new WrongPasswordException("Das Passwort ist falsch.");
                    if (!allowLegacyLogin) throw new LegacyLoginException();

                    // Ausdrücklich bestätigt: Konto aus älteren Versionen, das Login nutzt noch das Passwort selbst.
                    // Einmal damit anmelden und das Login auf das abgeleitete Passwort umstellen.
                    await db.ChangePasswordAsync(password);
                    (userKey, vault, keys, admins) = await ConnectAsync(db, password, cache, confirmedUsers, ct);
                    try
                    {
                        await MigrateLoginAsync(db, password, dbPassword, ct);
                        cache.LoginMigrated = true;
                    }
                    catch (Exception mex) when (mex is not OperationCanceledException)
                    {
                        // Die Sitzung bleibt nutzbar, meldet sich aber weiter mit dem Passwort selbst an. Nicht verschweigen:
                        // Der Benutzer soll wissen, dass die Umstellung beim nächsten Anmelden erneut nötig ist.
                        migrationFailed = db.Translate(mex).Message;
                    }
                }
            }
            catch (Exception ex) when ((ex is ServerUnreachableException || db.IsConnectionProblem(ex)) && cache.ReadKeys() is not null)
            {
                // Erreichbar, aber mit anderem Zertifikat: nicht still offline weiterarbeiten, sondern deutlich melden.
                if (ex is not ServerUnreachableException && await ServerCertificates.CheckChangedAsync(profile, ct) is { } changed) throw changed;
                (userKey, vault, keys, admins) = await UnlockOfflineAsync(cache, profile, password, ct);
                EnforceOfflinePolicy(cache, vault);
                state = DataSourceState.Offline;
            }
            catch (ClientTooOldException tooOld) when (cache.ReadKeys() is not null)
            {
                // Datenbank verlangt eine neuere Version: Statt gar nichts zu zeigen, die lokale Kopie nur lesbar öffnen.
                // Das Passwort prüft UnlockOfflineAsync wie im Offline-Fall.
                (userKey, vault, keys, admins) = await UnlockOfflineAsync(cache, profile, password, ct);
                EnforceOfflinePolicy(cache, vault);
                state = DataSourceState.Offline;
                outdated = tooOld;
            }

            source = new ServerDataSource(db, cache, userKey, vault, keys, admins, state) { _outdated = outdated };
            if (migrationFailed is not null)
                source.RaiseNotice("Dein Konto konnte nicht auf das neue Anmeldeverfahren umgestellt werden: " + migrationFailed +
                    " Bis zur Umstellung meldet sich IT-Desk weiter mit deinem Passwort am Datenbankserver an. Beim nächsten Verbinden wird erneut gefragt.");
            if (state == DataSourceState.Online)
            {
                try { await source.SyncLockedAsync(raise: false, ct); }
                catch (DataSourceException) when (source.State == DataSourceState.Offline) { /* Verbindung gerade weg: mit lokaler Kopie weiter */ }
                // Umstieg auf die quantensicheren Verfahren (nur bestätigte Administratoren). Scheitert er, bleibt die Sitzung nutzbar;
                // die nächste Anmeldung versucht es erneut.
                try { await source.MaintainPostQuantumAsync(ct); }
                catch (DataSourceException ex) when (ex is not TeamKeyChangedException)
                {
                    source.RaiseNotice("Die Umstellung auf quantensichere Schlüssel ist noch nicht abgeschlossen: " + ex.Message +
                        " Bei der nächsten Anmeldung wird es erneut versucht.");
                }
            }
            if (outdated is null) source.StartListener();
            return source;
        }
        catch (Exception ex)
        {
            var translated = db.Translate(ex);
            if (profile.Tls == TlsMode.Pinned && ex is not ServerCertificateException && db.IsConnectionProblem(ex)
                && await ServerCertificates.CheckChangedAsync(profile, ct) is { } changed)
                translated = changed;
            if (source is not null) await source.DisposeAsync();
            else
            {
                vault?.Dispose();
                userKey?.Dispose();
                cache?.Dispose();
                await db.DisposeAsync();
            }
            throw translated;
        }
    }

    /// <summary>Stellt das eigene Login vom Klartext-Passwort auf das abgeleitete Login-Passwort um.</summary>
    private static async Task MigrateLoginAsync(ServerBackend db, string password, string dbPassword, CancellationToken ct)
    {
        await using (var conn = await db.OpenAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            await db.SetOwnPasswordAsync(conn, tx, db.Profile.Username, password, dbPassword, ct);
            await tx.CommitAsync(ct);
        }
        await db.ChangePasswordAsync(dbPassword);
    }

    private static async Task<(UserPrivateKey, Vault, CachedKeys, AdminHistory?)> ConnectAsync(ServerBackend db, string password, LocalCache cache,
        IReadOnlyCollection<string>? confirmedUsers, CancellationToken ct)
    {
        var profile = db.Profile;
        await using var conn = await db.OpenAsync(ct);
        if (!await ServerBackend.ScalarAsync<bool>(conn, null, db.SchemaExistsSql, ct))
            throw new ServerNotSetUpException($"IT-Desk ist in der Datenbank „{profile.Database}“ auf {profile.Host} noch nicht eingerichtet.");
        if (await ServerBackend.ScalarAsync<bool>(conn, null, db.PrivilegedSql, ct))
            throw new DataSourceException("Bitte nicht mit einem Administratorkonto des Datenbankservers anmelden, sondern mit dem eigenen IT-Desk-Benutzer (z. B. dem bei der Einrichtung angelegten Administrator).");

        var info = await SchemaInfo.ReadAsync(conn, null, ct);
        if (info.ClientTooOld(db.ClientSchema) is { } tooOld) throw tooOld;
        if (info.SchemaVersion < db.CurrentSchema)
            throw new SchemaOutdatedException(info.SchemaVersion, db.CurrentSchema);

        var row = await ReadOwnRowAsync(db, conn, null, ct);
        if (row is null && cache.ReadKeys() is not null && !await ServerBackend.ScalarAsync<bool>(conn, null, db.IsAdminSql, ct))
        {
            cache.Clear();
            throw new AccessRevokedException();
        }
        row ??= await BootstrapAsync(db, conn, profile.Username, password, ct);

        // Eigener Signaturschlüssel: entsteht nur hier, auf dem Rechner des Benutzers, mit seinem Passwort. Quantensichere
        // Schlüssel (hybrider Signaturschlüssel, ML-KEM) kommen weiter unten dazu, sobald der Team-Schlüssel offen ist.
        if (Legacy && row.Material.SigningPublicKey is null)
            row = await AddOwnSigningKeyAsync(db, conn, row, password, ct);

        // Downgrade-Schutz: Wer auf diesem Rechner schon einen ML-KEM-Schlüssel hatte, verliert ihn nicht still (das kann
        // nur ein Zurücksetzen durch einen Administrator, und das erzeugt wieder einen).
        if (!Legacy && cache.ReadKeys() is { Material.HasKem: true } && !row.Material.HasKem)
            throw new TeamKeyChangedException("Dein quantensicherer Schlüssel fehlt in der Datenbank, obwohl dieser Rechner ihn schon kannte. " +
                "Das passiert, wenn die Datenbank aus einer alten Sicherung zurückgespielt wurde – oder wenn jemand sie verändert hat. " +
                "IT-Desk verbindet sich deshalb nicht.");

        // Eigene Zeile, Team-Schlüssel, Log und Kette in einem Schnappschuss (geteilte Sperre): Ein gleichzeitiger
        // Schlüsselwechsel ist entweder ganz oder gar nicht zu sehen.
        var (snapRow, snapVault, log, chain) = await ReadTrustAsync(db, conn, ct);
        row = snapRow ?? throw new AccessRevokedException();
        var (generation, check) = snapVault ?? throw new DataSourceException("Der Team-Schlüssel fehlt in der Datenbank.");
        if (row.KeyGeneration != generation)
            throw new DataSourceException("Dein Zugang verweist auf einen veralteten Team-Schlüssel. Bitte einen Administrator, dein Passwort zurückzusetzen.");

        var userKey = await Task.Run(() => TeamCrypto.Unlock(row.Material, password), ct);
        try
        {
            var vault = userKey.OpenVault(row.VaultKey, profile.Username);
            try
            {
                VerifyCheck(vault, check, generation);
                if (!Legacy)
                {
                    var upgraded = await UpgradeOwnKeysAsync(db, conn, row, password, vault, generation, ct);
                    if (upgraded is not null)
                    {
                        row = upgraded;
                        var previous = userKey;
                        userKey = await Task.Run(() => TeamCrypto.Unlock(row.Material, password), ct);
                        previous.Dispose();
                    }
                }
                var pinnedAdmins = cache.AdminHead;
                var admins = CheckAdmins(log, pinnedAdmins);
                if (cache.ChainHead is null && row.Role == ServerRole.Admin)
                {
                    // Datenbank aus der Zeit vor dem Administrator-Log (oder auf ausdrücklichen Wunsch neu übernommen):
                    // Der erste Administrator legt Log, Glied und Bestätigungen an bzw. ergänzt das fehlende Glied.
                    if (admins is null && chain.Count == 0 && pinnedAdmins is null)
                        (admins, chain) = await StartTrustAsync(db, conn, userKey, row.Material.PublicKey, profile.Username, vault, generation, confirmedUsers, ct);
                    else if (admins is not null && chain.Count == 0 && admins.Current.IsAdmin(profile.Username))
                        chain = await StartChainAsync(db, conn, admins, userKey, profile.Username, vault, generation, ct);
                }
                var head = CheckChain(chain, admins, cache.ChainHead, pinnedAdmins?.Seq ?? 0, generation, vault);
                RequireHybridWrap(chain, generation, row.VaultKey);
                var keys = new CachedKeys(row.DisplayName, row.Role, row.Material, row.VaultKey, generation, check, row.MustChangePassword);
                await Task.Run(() => ReconcileCache(cache, keys, password, vault, profile.Username), ct);
                cache.WriteKeys(keys);
                if (admins is not null) cache.AdminHead = admins.Head;
                if (head is not null) cache.ChainHead = head;
                return (userKey, vault, keys, admins);
            }
            catch
            {
                vault.Dispose();
                throw;
            }
        }
        catch
        {
            userKey.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Passt eine vorhandene lokale Kopie an den Server an: Nach einem Schlüsselwechsel werden offene Änderungen auf den neuen
    /// Team-Schlüssel umgeschlüsselt; gehört die Kopie zu einer anderen (z. B. neu angelegten) Datenbank, wird sie verworfen.
    /// </summary>
    private static void ReconcileCache(LocalCache cache, CachedKeys current, string password, Vault vault, string login)
    {
        var old = cache.ReadKeys();
        if (old is null)
        {
            cache.Reset(pending: true);
            return;
        }
        if (old.KeyGeneration == current.KeyGeneration && old.Check.AsSpan().SequenceEqual(current.Check)) return;

        if (old.KeyGeneration < current.KeyGeneration && cache.PendingCount > 0)
        {
            try
            {
                using var oldUser = TeamCrypto.Unlock(old.Material, password);
                using var oldVault = oldUser.OpenVault(old.VaultKey, login);
                VerifyCheck(oldVault, old.Check, old.KeyGeneration);
                cache.Reencrypt(oldVault, vault);
                cache.Reset(pending: false);
                return;
            }
            catch (Exception)
            {
                // alter Schlüssel nicht mehr zu öffnen → offene Änderungen sind nicht zu retten
            }
        }
        cache.Reset(pending: true);
    }

    private static async Task<(UserPrivateKey, Vault, CachedKeys, AdminHistory?)> UnlockOfflineAsync(LocalCache cache, ServerProfile profile, string password, CancellationToken ct)
    {
        var keys = cache.ReadKeys()!;
        UserPrivateKey userKey;
        try { userKey = await Task.Run(() => TeamCrypto.Unlock(keys.Material, password), ct); }
        catch (WrongPasswordException)
        {
            throw new WrongPasswordException($"Der Server {profile.Host}:{profile.Port} ist nicht erreichbar, und das Passwort passt nicht zur lokalen Kopie.");
        }
        try
        {
            var vault = userKey.OpenVault(keys.VaultKey, profile.Username);
            try
            {
                VerifyCheck(vault, keys.Check, keys.KeyGeneration);
                return (userKey, vault, keys, null); // Administrator-Log wird beim nächsten Abgleich geprüft
            }
            catch
            {
                vault.Dispose();
                throw;
            }
        }
        catch
        {
            userKey.Dispose();
            throw;
        }
    }

    private sealed record OwnRow(string? DisplayName, ServerRole Role, UserKeyMaterial Material, byte[] VaultKey, int KeyGeneration, bool MustChangePassword);

    private static async Task<OwnRow?> ReadOwnRowAsync(ServerBackend db, DbConnection conn, DbTransaction? tx, CancellationToken ct)
    {
        await using var cmd = ServerBackend.Command(conn, tx, $"""
            SELECT display_name, role, public_key, private_key, kdf_salt, kdf_mem, kdf_passes, vault_key, key_generation, must_change_password,
              signing_key, signing_private, kem_key, kem_private
            FROM itdesk.users WHERE login = {db.CurrentUser}
            """);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new OwnRow(
            r.IsDBNull(0) ? null : r.GetString(0),
            ServerRoles.FromDb(r.GetString(1)),
            new UserKeyMaterial
            {
                PublicKey = r.GetFieldValue<byte[]>(2),
                WrappedPrivateKey = r.GetFieldValue<byte[]>(3),
                Salt = r.GetFieldValue<byte[]>(4),
                MemoryKiB = r.GetInt32(5),
                Passes = r.GetInt32(6),
                SigningPublicKey = r.IsDBNull(10) ? null : r.GetFieldValue<byte[]>(10),
                WrappedSigningKey = r.IsDBNull(11) ? null : r.GetFieldValue<byte[]>(11),
                KemPublicKey = r.IsDBNull(12) ? null : r.GetFieldValue<byte[]>(12),
                WrappedKemKey = r.IsDBNull(13) ? null : r.GetFieldValue<byte[]>(13),
            },
            r.GetFieldValue<byte[]>(7),
            r.GetInt32(8),
            r.GetBoolean(9));
    }

    private static async Task<(int Generation, byte[] Check)?> ReadVaultAsync(DbConnection conn, DbTransaction? tx, CancellationToken ct)
    {
        await using var cmd = ServerBackend.Command(conn, tx, "SELECT key_generation, check_blob FROM itdesk.vault WHERE id = 1");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (r.GetInt32(0), r.GetFieldValue<byte[]>(1)) : null;
    }

    private static void VerifyCheck(Vault vault, byte[] check, int generation)
    {
        if (vault.DecryptString(check, CheckPurpose(generation)) != CheckText)
            throw new InvalidDataSourceException("Der Team-Schlüssel passt nicht zur Datenbank.");
    }

    // ───────────────────────────── Administratoren und Schlüsselkette ─────────────────────────────

    /// <summary>
    /// Erzeugt den persönlichen Signaturschlüssel (nur hier, mit dem eigenen Passwort) und legt ihn in der eigenen Zeile ab.
    /// Hat ein anderer Rechner desselben Kontos gerade einen gesetzt, gilt dessen.
    /// </summary>
    private static async Task<OwnRow> AddOwnSigningKeyAsync(ServerBackend db, DbConnection conn, OwnRow row, string password, CancellationToken ct)
    {
        var material = await Task.Run(() => TeamCrypto.AddClassicSigningKey(row.Material, password), ct);
        await using (var cmd = ServerBackend.Command(conn, null, $"""
            UPDATE itdesk.users SET signing_key = @k, signing_private = @p
            WHERE login = {db.CurrentUser} AND signing_key IS NULL AND public_key = @pub
            """))
        {
            ServerBackend.Add(cmd, "k", material.SigningPublicKey, DbType.Binary);
            ServerBackend.Add(cmd, "p", material.WrappedSigningKey, DbType.Binary);
            ServerBackend.Add(cmd, "pub", material.PublicKey, DbType.Binary);
            if (await cmd.ExecuteNonQueryAsync(ct) == 1) return row with { Material = material };
        }
        return await ReadOwnRowAsync(db, conn, null, ct) ?? throw new AccessRevokedException();
    }

    /// <summary>Eigene Zeile, Team-Schlüssel, Administrator-Log und Schlüsselkette gemeinsam lesen (geteilte Sperre: kein halber Stand eines Wechsels).</summary>
    private static async Task<(OwnRow? Row, (int Generation, byte[] Check)? Vault, List<AdminLogEntry> Log, List<KeyChainLink> Chain)> ReadTrustAsync(
        ServerBackend db, DbConnection conn, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        await db.LockVaultAsync(conn, tx, exclusive: false, ct);
        var row = await ReadOwnRowAsync(db, conn, tx, ct);
        var vault = await ReadVaultAsync(conn, tx, ct);
        var log = await ReadAdminLogAsync(conn, tx, ct);
        var chain = await ReadChainAsync(conn, tx, ct);
        await tx.CommitAsync(ct);
        return (row, vault, log, chain);
    }

    private static async Task<List<AdminLogEntry>> ReadAdminLogAsync(DbConnection conn, DbTransaction? tx, CancellationToken ct)
    {
        var list = new List<AdminLogEntry>();
        await using var cmd = ServerBackend.Command(conn, tx, "SELECT seq, action, login, signing_key, prev_hash, signer, signature FROM itdesk.admin_log ORDER BY seq");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var action = r.GetString(1) switch
            {
                "add" => AdminAction.Add,
                "remove" => AdminAction.Remove,
                "rekey" => AdminAction.Rekey,
                _ => throw TeamKeyChangedException.AdminsChanged(),
            };
            list.Add(new AdminLogEntry(r.GetInt32(0), action, r.GetString(2), r.IsDBNull(3) ? null : r.GetFieldValue<byte[]>(3),
                r.GetFieldValue<byte[]>(4), r.GetString(5), r.GetFieldValue<byte[]>(6)));
        }
        return list;
    }

    private static async Task InsertAdminLogAsync(DbConnection conn, DbTransaction tx, AdminLogEntry e, CancellationToken ct)
    {
        await using var cmd = ServerBackend.Command(conn, tx,
            "INSERT INTO itdesk.admin_log(seq, action, login, signing_key, prev_hash, signer, signature) VALUES (@s, @a, @l, @k, @p, @n, @sig)");
        ServerBackend.Add(cmd, "s", e.Seq, DbType.Int32);
        ServerBackend.Add(cmd, "a", e.Action switch { AdminAction.Add => "add", AdminAction.Rekey => "rekey", _ => "remove" }, DbType.String);
        ServerBackend.Add(cmd, "l", e.Login, DbType.String);
        ServerBackend.Add(cmd, "k", e.SigningKey, DbType.Binary);
        ServerBackend.Add(cmd, "p", e.PrevHash, DbType.Binary);
        ServerBackend.Add(cmd, "n", e.Signer, DbType.String);
        ServerBackend.Add(cmd, "sig", e.Signature, DbType.Binary);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<List<KeyChainLink>> ReadChainAsync(DbConnection conn, DbTransaction? tx, CancellationToken ct)
    {
        var list = new List<KeyChainLink>();
        await using var cmd = ServerBackend.Command(conn, tx, "SELECT generation, commitment, admin_seq, signer, signature, flags FROM itdesk.key_chain ORDER BY generation");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new KeyChainLink(r.GetInt32(0), r.GetFieldValue<byte[]>(1), r.GetInt32(2), r.GetString(3), r.GetFieldValue<byte[]>(4), r.GetInt32(5)));
        return list;
    }

    private static async Task InsertChainAsync(DbConnection conn, DbTransaction tx, KeyChainLink link, CancellationToken ct)
    {
        await using var cmd = ServerBackend.Command(conn, tx,
            "INSERT INTO itdesk.key_chain(generation, commitment, admin_seq, signer, signature, flags) VALUES (@g, @c, @s, @n, @sig, @f)");
        ServerBackend.Add(cmd, "f", link.Flags, DbType.Int32);
        ServerBackend.Add(cmd, "g", link.Generation, DbType.Int32);
        ServerBackend.Add(cmd, "c", link.Commitment, DbType.Binary);
        ServerBackend.Add(cmd, "s", link.AdminSeq, DbType.Int32);
        ServerBackend.Add(cmd, "n", link.Signer, DbType.String);
        ServerBackend.Add(cmd, "sig", link.Signature, DbType.Binary);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Prüft das Administrator-Log gegen den gemerkten Stand. Leeres Log: <c>null</c> (ältere Datenbank), es sei denn, dieser
    /// Rechner kannte schon eines – dann wurde es entfernt.
    /// </summary>
    private static AdminHistory? CheckAdmins(List<AdminLogEntry> log, (int Seq, byte[] Hash)? pinned)
    {
        if (log.Count == 0) return pinned is null ? null : throw TeamKeyChangedException.AdminsChanged();
        return AdminLog.Verify(log, pinned) ?? throw TeamKeyChangedException.AdminsChanged();
    }

    /// <summary>
    /// Datenbank aus der Zeit vor dem Administrator-Log: Der erste Administrator, der sich anmeldet, nimmt sich ins Log auf,
    /// unterschreibt das Glied des aktuellen Team-Schlüssels und bestätigt die vorhandenen öffentlichen Schlüssel (Stand bei
    /// Einführung – Vertrauen beim ersten Mal). Weitere Administratoren werden per Fingerabdruck bestätigt.
    /// </summary>
    private static async Task<(AdminHistory, List<KeyChainLink>)> StartTrustAsync(ServerBackend db, DbConnection conn, UserPrivateKey key,
        byte[] ownPublicKey, string login, Vault vault, int generation, IReadOnlyCollection<string>? confirmedUsers, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        await db.LockVaultAsync(conn, tx, exclusive: true, ct);
        var log = await ReadAdminLogAsync(conn, tx, ct);
        var chain = await ReadChainAsync(conn, tx, ct);
        if (log.Count > 0 || chain.Count > 0 || (await ReadVaultAsync(conn, tx, ct))?.Generation != generation)
        {
            // inzwischen von jemand anderem angelegt bzw. Schlüssel gewechselt: wie gelesen prüfen
            await tx.CommitAsync(ct);
            return (CheckAdmins(log, null) ?? throw TeamKeyChangedException.AdminsChanged(), chain);
        }

        // Nur Benutzer bestätigen, deren Namen der Administrator in genau dieser Zusammensetzung gesehen und bestätigt hat
        // (Vertrauen beim ersten Mal auf Namensebene: die Schlüssel selbst kann er nicht beurteilen). Logins streng prüfen
        // (Schreibweise, keine Varianten), damit keine Zeile an der angezeigten Liste vorbeikommt.
        var users = await ReadPublicKeysAsync(conn, tx, ct);
        if (users.Any(u => !ServerProfile.IsValidLogin(u.Login)))
            throw new TeamKeyChangedException("In der Datenbank steht ein ungültiger Benutzername. Jemand hat sie verändert – melde dich nicht an und kläre das mit dem Betreiber.");
        // Eigene Zeile: nur den Schlüssel bestätigen, der gerade den Team-Schlüssel geöffnet hat, nicht was der Server jetzt liefert.
        var own = users.FirstOrDefault(u => u.Login == login);
        if (own.PublicKey is null || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(own.PublicKey, ownPublicKey))
            throw new TeamKeyChangedException();
        var others = users.Where(u => u.Login != login).Select(u => u.Login).ToList();
        if (others.Count > 0 && (confirmedUsers is null || !others.ToHashSet(StringComparer.Ordinal).SetEquals(confirmedUsers)))
            throw new StartTrustRequiredException(others);

        var first = AdminLog.CreateFirst(login, key);
        await InsertAdminLogAsync(conn, tx, first, ct);
        var admins = AdminLog.Verify([first], null)!;
        var link = KeyChain.Create(generation, vault, admins.Current, login, key);
        await InsertChainAsync(conn, tx, link, ct);
        foreach (var (user, pub) in users)
            await SetKeyProofAsync(conn, tx, user, UserKeyProof.Sign(key, user, user == login ? ownPublicKey : pub), login, ct);
        await tx.CommitAsync(ct);
        return (admins, [link]);
    }

    /// <summary>Log vorhanden, Kette fehlt (auf ausdrücklichen Wunsch neu übernommen): Glied des aktuellen Schlüssels anlegen.</summary>
    private static async Task<List<KeyChainLink>> StartChainAsync(ServerBackend db, DbConnection conn, AdminHistory admins, UserPrivateKey key,
        string login, Vault vault, int generation, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        await db.LockVaultAsync(conn, tx, exclusive: true, ct);
        var chain = await ReadChainAsync(conn, tx, ct);
        var current = CheckAdmins(await ReadAdminLogAsync(conn, tx, ct), admins.Head) ?? throw TeamKeyChangedException.AdminsChanged();
        if (chain.Count == 0 && (await ReadVaultAsync(conn, tx, ct))?.Generation == generation)
        {
            // Nur das Glied: Bestätigungen hängen nicht an der Kette und werden hier bewusst nicht erneuert.
            var link = KeyChain.Create(generation, vault, current.Current, login, key);
            await InsertChainAsync(conn, tx, link, ct);
            chain = [link];
        }
        await tx.CommitAsync(ct);
        return chain;
    }

    private static async Task<List<(string Login, byte[] PublicKey)>> ReadPublicKeysAsync(DbConnection conn, DbTransaction tx, CancellationToken ct)
    {
        var users = new List<(string Login, byte[] PublicKey)>();
        await using var cmd = ServerBackend.Command(conn, tx, "SELECT login, public_key FROM itdesk.users ORDER BY login");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) users.Add((r.GetString(0), r.GetFieldValue<byte[]>(1)));
        return users;
    }

    private static async Task SetKeyProofAsync(DbConnection conn, DbTransaction tx, string login, byte[] proof, string signer, CancellationToken ct)
    {
        await using var cmd = ServerBackend.Command(conn, tx, "UPDATE itdesk.users SET key_proof = @p, key_proof_by = @b WHERE login = @l");
        ServerBackend.Add(cmd, "p", proof, DbType.Binary);
        ServerBackend.Add(cmd, "b", signer, DbType.String);
        ServerBackend.Add(cmd, "l", login, DbType.String);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Prüft den Team-Schlüssel gegen die Schlüsselkette. Mit gemerktem Glied (<paramref name="head"/>) muss eine lückenlose,
    /// von Administratoren unterschriebene Kette bis zum aktuellen Schlüssel führen, deren neue Glieder mindestens auf dem
    /// zuletzt gemerkten Log-Stand <paramref name="minAdminSeq"/> stehen. Ohne gemerktes Glied wird das aktuelle geprüft.
    /// Ohne Administrator-Log (ältere Datenbank) gibt es nichts zu prüfen. Liefert das zu merkende Glied.
    /// </summary>
    private static (int Generation, byte[] Hash)? CheckChain(List<KeyChainLink> chain, AdminHistory? admins, (int Generation, byte[] Hash)? head,
        int minAdminSeq, int generation, Vault vault)
    {
        if (admins is null)
        {
            if (chain.Count > 0 || head is not null) throw new TeamKeyChangedException();
            return null;
        }
        var verified = KeyChain.Verify(chain, admins, head, minAdminSeq, generation, vault) ?? throw new TeamKeyChangedException();
        return (verified.Generation, KeyChain.Hash(verified));
    }

    /// <summary>
    /// Vertrauen in den bisherigen Team-Schlüssel dieser Datenquelle verwerfen, damit die nächste Anmeldung den Schlüssel auf
    /// dem Server neu übernimmt. Nur auf ausdrückliche Bestätigung des Benutzers (z. B. Datenbank absichtlich neu eingerichtet).
    /// </summary>
    public static void ForgetTeamKey(ServerProfile profile)
    {
        using var cache = LocalCache.Open(profile);
        cache.ForgetChain();
    }

    /// <summary>Erste Anmeldung des Administrators nach der Einrichtung: Schlüsselpaare, Team-Schlüssel, Log und Kette erzeugen.</summary>
    private static async Task<OwnRow> BootstrapAsync(ServerBackend db, DbConnection conn, string login, string password, CancellationToken ct)
    {
        if (!await ServerBackend.ScalarAsync<bool>(conn, null, db.IsAdminSql, ct))
            throw new DataSourceException($"Für das Konto „{login}“ ist in IT-Desk noch kein Zugang eingerichtet. Ein Administrator kann dich unter Extras → Benutzer & Rechte anlegen.");

        var material = await Task.Run(() => Legacy
            ? TeamCrypto.AddClassicSigningKey(TeamCrypto.CreateLegacyUserKeys(password), password)
            : TeamCrypto.AddSigningKey(TeamCrypto.CreateUserKeys(password), password), ct);
        using var key = await Task.Run(() => TeamCrypto.Unlock(material, password), ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await db.LockVaultAsync(conn, tx, exclusive: true, ct);
        if (await ReadOwnRowAsync(db, conn, tx, ct) is { } existing) return existing; // gleichzeitig schon angelegt
        if (await ReadVaultAsync(conn, tx, ct) is not null)
            throw new DataSourceException($"Für das Konto „{login}“ fehlt der Schlüssel. Ein anderer Administrator muss dir unter Extras → Benutzer & Rechte Zugang geben.");

        using var team = Vault.CreateTeam();
        const int generation = 1;
        await using (var cmd = ServerBackend.Command(conn, tx, "INSERT INTO itdesk.vault(id, key_generation, check_blob) VALUES (1, @g, @c)"))
        {
            ServerBackend.Add(cmd, "g", generation, DbType.Int32);
            ServerBackend.Add(cmd, "c", team.EncryptString(CheckText, CheckPurpose(generation)), DbType.Binary);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        var first = AdminLog.CreateFirst(login, key);
        await InsertAdminLogAsync(conn, tx, first, ct);
        // Neue Datenquelle: vom ersten Glied an nur hybrid verpackt.
        await InsertChainAsync(conn, tx, KeyChain.Create(generation, team, AdminLog.Verify([first], null)!.Current, login, key,
            Legacy ? 0 : KeyChain.PostQuantumRequired), ct);
        await InsertUserRowAsync(conn, tx, login, null, ServerRole.Admin, material, TeamCrypto.WrapVaultFor(team, material, login),
            UserKeyProof.Sign(key, login, material.PublicKey, material.KemPublicKey), login, generation, mustChange: false, ct);
        await tx.CommitAsync(ct);
        return (await ReadOwnRowAsync(db, conn, null, ct))!;
    }

    private static async Task InsertUserRowAsync(DbConnection conn, DbTransaction tx, string login, string? displayName, ServerRole role,
        UserKeyMaterial material, byte[] wrappedVault, byte[] keyProof, string proofBy, int generation, bool mustChange, CancellationToken ct)
    {
        await using var cmd = ServerBackend.Command(conn, tx, """
            INSERT INTO itdesk.users(login, display_name, role, public_key, private_key, kdf_salt, kdf_mem, kdf_passes, vault_key,
              key_proof, key_proof_by, signing_key, signing_private, kem_key, kem_private, key_generation, must_change_password)
            VALUES (@l, @n, @r, @pub, @priv, @salt, @mem, @passes, @vk, @proof, @by, @sk, @sp, @kk, @kp, @g, @must)
            """);
        ServerBackend.Add(cmd, "kk", material.KemPublicKey, DbType.Binary);
        ServerBackend.Add(cmd, "kp", material.WrappedKemKey, DbType.Binary);
        ServerBackend.Add(cmd, "by", proofBy, DbType.String);
        ServerBackend.Add(cmd, "sk", material.SigningPublicKey, DbType.Binary);
        ServerBackend.Add(cmd, "sp", material.WrappedSigningKey, DbType.Binary);
        ServerBackend.Add(cmd, "l", login, DbType.String);
        ServerBackend.Add(cmd, "n", Clean(displayName), DbType.String);
        ServerBackend.Add(cmd, "r", role.ToDb(), DbType.String);
        ServerBackend.Add(cmd, "pub", material.PublicKey, DbType.Binary);
        ServerBackend.Add(cmd, "priv", material.WrappedPrivateKey, DbType.Binary);
        ServerBackend.Add(cmd, "salt", material.Salt, DbType.Binary);
        ServerBackend.Add(cmd, "mem", material.MemoryKiB, DbType.Int32);
        ServerBackend.Add(cmd, "passes", material.Passes, DbType.Int32);
        ServerBackend.Add(cmd, "vk", wrappedVault, DbType.Binary);
        ServerBackend.Add(cmd, "proof", keyProof, DbType.Binary);
        ServerBackend.Add(cmd, "g", generation, DbType.Int32);
        ServerBackend.Add(cmd, "must", mustChange, DbType.Boolean);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ───────────────────────────── Ausführung (nur online) ─────────────────────────────

    private enum Mode { Read, Write, Exclusive }

    /// <summary>
    /// Führt einen Server-Vorgang (Benutzerverwaltung, Passwort, Schlüsselwechsel) in einer Transaktion aus. Schreiben:
    /// geteilte Sperre auf den Team-Schlüssel, damit nie mit einem gerade ersetzten Schlüssel geschrieben wird.
    /// </summary>
    private async Task<T> RunAsync<T>(Mode mode, Func<DbConnection, DbTransaction, Task<T>> body, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfOutdated();
        ThrowIfWorkingOffline();
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await _db.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(mode == Mode.Read ? _db.SnapshotIsolation : IsolationLevel.ReadCommitted, ct);
            if (mode != Mode.Read) await _db.LockVaultAsync(conn, tx, mode == Mode.Exclusive, ct);
            await EnsureCurrentKeyAsync(conn, tx, ct);
            _pendingAdmins = null;
            var result = await body(conn, tx);
            await tx.CommitAsync(ct);
            if (_pendingAdmins is { } changedAdmins)
            {
                _admins = changedAdmins;
                lock (_cacheLock) _cache.AdminHead = changedAdmins.Head;
                StateChanged?.Invoke();
            }
            SetState(DataSourceState.Online);
            return result;
        }
        catch (ClientTooOldException tooOld)
        {
            MarkOutdated(tooOld);
            throw;
        }
        catch (Exception ex) when (_db.IsConnectionProblem(ex))
        {
            SetState(DataSourceState.Offline);
            throw _db.Translate(ex);
        }
        catch (Exception ex)
        {
            throw _db.Translate(ex);
        }
        finally
        {
            _pendingAdmins = null;
            _gate.Release();
        }
    }

    private Task RunAsync(Mode mode, Func<DbConnection, DbTransaction, Task> body, CancellationToken ct) =>
        RunAsync<bool>(mode, async (c, t) => { await body(c, t); return true; }, ct);

    /// <summary>
    /// Prüft, ob der Zugang noch besteht, übernimmt Rollenänderungen und wechselt nach einem Schlüsselwechsel auf den neuen
    /// Team-Schlüssel (der lokale Cache wird dabei mit umgeschlüsselt).
    /// </summary>
    private async Task EnsureCurrentKeyAsync(DbConnection conn, DbTransaction tx, CancellationToken ct)
    {
        int generation, userGeneration;
        byte[] check, wrapped;
        ServerRole role;
        bool mustChange;
        string? displayName;
        await using (var cmd = ServerBackend.Command(conn, tx, $"""
            SELECT v.key_generation, v.check_blob, u.key_generation, u.vault_key, u.role, u.must_change_password, u.display_name
            FROM itdesk.vault v LEFT JOIN itdesk.users u ON u.login = {_db.CurrentUser} WHERE v.id = 1
            """))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct))
            {
                await r.DisposeAsync();
                await ThrowVaultMissingAsync(conn, tx, ct);
            }
            if (r.IsDBNull(2))
            {
                lock (_cacheLock) _cache.Clear();
                throw new AccessRevokedException();
            }
            generation = r.GetInt32(0);
            check = r.GetFieldValue<byte[]>(1);
            userGeneration = r.GetInt32(2);
            wrapped = r.GetFieldValue<byte[]>(3);
            role = ServerRoles.FromDb(r.GetString(4));
            mustChange = r.GetBoolean(5);
            displayName = r.IsDBNull(6) ? null : r.GetString(6);
        }

        // Administrator-Log bei jedem Vorgang prüfen: Wer bestätigter Administrator ist, entscheidet nur das Log.
        var log = await ReadAdminLogAsync(conn, tx, ct);
        (int Seq, byte[] Hash)? pinnedAdmins;
        lock (_cacheLock) pinnedAdmins = _cache.AdminHead;
        var admins = CheckAdmins(log, pinnedAdmins);

        var wasConfirmed = IsConfirmedAdmin;
        var roleChanged = role != Role;
        var changed = roleChanged || mustChange != MustChangePassword || displayName != UserDisplayName;
        Role = role;
        MustChangePassword = mustChange;
        UserDisplayName = displayName;

        if (generation != _keyGeneration)
        {
            if (generation < _keyGeneration) throw new TeamKeyChangedException();
            if (userGeneration != generation)
                throw new DataSourceException("Der Team-Schlüssel wurde gewechselt, dein Zugang aber nicht erneuert. Bitte einen Administrator, dein Passwort zurückzusetzen.");
            var chain = await ReadChainAsync(conn, tx, ct);
            var vault = _userKey.OpenVault(wrapped, Login);
            (int Generation, byte[] Hash)? head;
            try
            {
                VerifyCheck(vault, check, generation);
                lock (_cacheLock) head = _cache.ChainHead;
                head = CheckChain(chain, admins, head, pinnedAdmins?.Seq ?? 0, generation, vault);
                RequireHybridWrap(chain, generation, wrapped);
            }
            catch
            {
                vault.Dispose();
                throw;
            }
            SwapVault(vault, generation, wrapped, check);
            if (head is not null)
                lock (_cacheLock) _cache.ChainHead = head;
        }
        else if (changed)
        {
            lock (_cacheLock) SaveKeysLocked();
        }
        _admins = admins;
        if (admins is not null && (pinnedAdmins is null || pinnedAdmins.Value.Seq != admins.Current.Seq))
            lock (_cacheLock) _cache.AdminHead = admins.Head;
        if (roleChanged || wasConfirmed != IsConfirmedAdmin)
        {
            _forceFull = true; // Administratoren sehen alle Ordner, andere evtl. nicht → Kopie vollständig neu abgleichen
            StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Team-Schlüssel nicht lesbar: Wurde die Datenbank inzwischen migriert, blendet die Row-Level-Security für diese
    /// (veraltete) Version alles aus. Dann klar „bitte aktualisieren“ melden statt „Schlüssel fehlt“.
    /// </summary>
    private async Task ThrowVaultMissingAsync(DbConnection conn, DbTransaction tx, CancellationToken ct)
    {
        var info = await SchemaInfo.ReadAsync(conn, tx, ct);
        if (info.ClientTooOld(_db.ClientSchema) is { } tooOld) throw tooOld;
        throw new DataSourceException("Der Team-Schlüssel fehlt in der Datenbank.");
    }

    private void SwapVault(Vault vault, int generation, byte[] wrapped, byte[] check)
    {
        string? lost = null;
        lock (_cacheLock)
        {
            var old = _vault;
            try { _cache.Reencrypt(old, vault); }
            catch (Exception)
            {
                if (_cache.PendingCount > 0) lost = "Nach dem Wechsel des Team-Schlüssels konnten lokale, noch nicht übertragene Änderungen nicht übernommen werden.";
                _cache.Reset(pending: true);
                _lastMarker = null;
            }
            _vault = vault;
            _codec = new RecordCodec(vault, Login);
            _keyGeneration = generation;
            _wrappedVault = wrapped;
            _check = check;
            SaveKeysLocked();
            old.Dispose();
        }
        if (lost is not null) RaiseNotice(lost);
    }

    private void SaveKeysLocked() =>
        _cache.WriteKeys(new CachedKeys(UserDisplayName, Role, _material, _wrappedVault, _keyGeneration, _check, MustChangePassword));

    private void SetState(DataSourceState state)
    {
        if (_state == state) return;
        _state = state;
        StateChanged?.Invoke();
    }

    private void RaiseNotice(string message)
    {
        var handler = Notice;
        if (handler is not null) handler(message);
        else lock (_noticeBacklog) _noticeBacklog.Add(message);
    }

    private void ThrowIfOutdated()
    {
        if (_outdated is { } tooOld)
            throw new ClientTooOldException(tooOld.Message + " Bis dahin ist die lokale Kopie nur lesbar.", tooOld.RequiredVersion);
    }

    /// <summary>Datenbank wurde während der Sitzung auf eine neuere Version gehoben: ab jetzt nur lesen.</summary>
    private void MarkOutdated(ClientTooOldException tooOld)
    {
        if (_outdated is not null) return;
        _outdated = tooOld;
        SetState(DataSourceState.Offline);
        StateChanged?.Invoke();
        RaiseNotice(tooOld.Message + " Bis dahin ist die lokale Kopie nur lesbar.");
    }

    private void RequireEdit()
    {
        ThrowIfOutdated();
        if (Role == ServerRole.ReadOnly) throw new DataSourceException("Du hast für diese Datenquelle nur Leserechte.");
    }

    private void RequireAdmin()
    {
        if (Role != ServerRole.Admin) throw new DataSourceException("Nur Administratoren dürfen Benutzer verwalten.");
    }

    /// <summary>Für alles, was eine Signatur braucht: Administrator, der im geprüften Administrator-Log steht.</summary>
    private void RequireSignedAdmin()
    {
        RequireAdmin();
        if (!IsConfirmedAdmin) throw NotConfirmed();
    }

    private static DataSourceException NotConfirmed() => new(
        "Du bist als Administrator noch nicht bestätigt. Nenne einem bestätigten Administrator deinen Fingerabdruck " +
        "(Passwort ändern → Mein Konto), damit er dich unter Benutzer & Rechte bestätigt.");

    /// <summary>
    /// Administrator-Log innerhalb einer Transaktion mit exklusiver Sperre: neu lesen, gegen den Stand dieser Sitzung prüfen
    /// und sicherstellen, dass dieses Konto (noch) signieren darf.
    /// </summary>
    private async Task<AdminRoster> SignableRosterAsync(DbConnection conn, DbTransaction tx, CancellationToken ct)
    {
        var current = CheckAdmins(await ReadAdminLogAsync(conn, tx, ct), _admins?.Head);
        if (current is null || current.Current.KeyOf(Login) is not { } logged) throw NotConfirmed();
        // Nach dem Wechsel auf den hybriden Schlüssel, aber vor dessen Eintrag ins Log wäre jede Signatur ungültig.
        if (_userKey.SigningPublicKey is null || !logged.AsSpan().SequenceEqual(_userKey.SigningPublicKey))
            throw new DataSourceException("Dein Signaturschlüssel ist im Administrator-Log noch nicht auf dem aktuellen Stand. Melde dich neu an, " +
                "damit IT-Desk die Umstellung abschließt, und versuch es danach noch einmal.");
        return current.Current;
    }

    /// <summary>Hängt einen Eintrag ans Administrator-Log an und liefert den neuen Stand.</summary>
    private async Task<AdminRoster> AppendAdminAsync(DbConnection conn, DbTransaction tx, AdminRoster roster, AdminAction action, string login,
        byte[]? signingKey, CancellationToken ct)
    {
        AdminLogEntry entry;
        try { entry = AdminLog.Append(roster, action, login, signingKey, Login, _userKey); }
        catch (InvalidOperationException ex) { throw new DataSourceException(ex.Message); }
        await InsertAdminLogAsync(conn, tx, entry, ct);
        var log = await ReadAdminLogAsync(conn, tx, ct);
        _pendingAdmins = AdminLog.Verify(log, _admins?.Head) ?? throw TeamKeyChangedException.AdminsChanged();
        return _pendingAdmins.Current;
    }

    /// <summary>
    /// Bestätigungen, die ein (gerade entfernter) Administrator unterschrieben hatte, mit dem eigenen Schlüssel erneuern. Auch nach
    /// dem eigenen Wechsel auf den hybriden Signaturschlüssel (<paramref name="formerAdmin"/> = eigener Login, alter Stand).
    /// </summary>
    private async Task ResignProofsAsync(DbConnection conn, DbTransaction tx, AdminRoster oldRoster, string formerAdmin, CancellationToken ct)
    {
        var rows = new List<(string Login, byte[] PublicKey, byte[]? Kem)>();
        await using (var cmd = ServerBackend.Command(conn, tx, "SELECT login, public_key, key_proof, kem_key FROM itdesk.users WHERE key_proof_by = @b"))
        {
            ServerBackend.Add(cmd, "b", formerAdmin, DbType.String);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var login = r.GetString(0);
                var pub = r.GetFieldValue<byte[]>(1);
                var proof = r.IsDBNull(2) ? null : r.GetFieldValue<byte[]>(2);
                var kem = r.IsDBNull(3) ? null : r.GetFieldValue<byte[]>(3);
                // Nur Bestätigungen, die wirklich von ihm stammen: Fremdes wird nicht nachträglich gültig gemacht. Im selben Format
                // erneuern: Eine klassische Bestätigung wird nicht zur hybriden (dafür braucht es die Bestätigung des Benutzers).
                if (kem is not null && UserKeyProof.Check(oldRoster, formerAdmin, proof, login, pub, kem)) rows.Add((login, pub, kem));
                else if (UserKeyProof.Check(oldRoster, formerAdmin, proof, login, pub)) rows.Add((login, pub, null));
            }
        }
        foreach (var (user, pub, kem) in rows)
            await SetKeyProofAsync(conn, tx, user, UserKeyProof.Sign(_userKey, user, pub, kem), Login, ct);
    }

    // ───────────────────────────── Quantensichere Verfahren ─────────────────────────────

    /// <summary>
    /// Ergänzt die eigenen quantensicheren Schlüssel (nur hier, mit dem eigenen Passwort) und bestätigt den ML-KEM-Schlüssel mit
    /// dem Team-Schlüssel, damit ein Administrator ihn übernehmen kann. Ist der Team-Schlüssel noch klassisch verpackt, wird die
    /// Bestätigung für die aktuelle Generation erneuert. Liefert die geänderte eigene Zeile oder <c>null</c>.
    /// </summary>
    private static async Task<OwnRow?> UpgradeOwnKeysAsync(ServerBackend db, DbConnection conn, OwnRow row, string password, Vault vault, int generation,
        CancellationToken ct)
    {
        var login = db.Profile.Username;
        if (!TeamCrypto.NeedsUpgrade(row.Material))
        {
            if (TeamCrypto.IsHybridWrap(row.VaultKey)) return null;
            await using var cmd = ServerBackend.Command(conn, null, $"UPDATE itdesk.users SET kem_attest = @a WHERE login = {db.CurrentUser} AND kem_key = @kk");
            ServerBackend.Add(cmd, "a", TeamCrypto.AttestKem(vault, generation, login, row.Material.PublicKey, row.Material.KemPublicKey!), DbType.Binary);
            ServerBackend.Add(cmd, "kk", row.Material.KemPublicKey, DbType.Binary);
            await cmd.ExecuteNonQueryAsync(ct);
            return null;
        }

        var material = await Task.Run(() => TeamCrypto.UpgradeKeys(row.Material, password), ct);
        await using (var cmd = ServerBackend.Command(conn, null, $"""
            UPDATE itdesk.users SET signing_key = @sk, signing_private = @sp, kem_key = @kk, kem_private = @kp, kem_attest = @a
            WHERE login = {db.CurrentUser} AND public_key = @pub
              AND (signing_key = @old OR (signing_key IS NULL AND @old IS NULL))
              AND (kem_key = @kk OR kem_key IS NULL)
            """))
        {
            ServerBackend.Add(cmd, "sk", material.SigningPublicKey, DbType.Binary);
            ServerBackend.Add(cmd, "sp", material.WrappedSigningKey, DbType.Binary);
            ServerBackend.Add(cmd, "kk", material.KemPublicKey, DbType.Binary);
            ServerBackend.Add(cmd, "kp", material.WrappedKemKey, DbType.Binary);
            ServerBackend.Add(cmd, "a", TeamCrypto.AttestKem(vault, generation, login, material.PublicKey, material.KemPublicKey!), DbType.Binary);
            ServerBackend.Add(cmd, "pub", material.PublicKey, DbType.Binary);
            ServerBackend.Add(cmd, "old", row.Material.SigningPublicKey, DbType.Binary);
            if (await cmd.ExecuteNonQueryAsync(ct) == 1) return row with { Material = material };
        }
        // Ein anderer Rechner desselben Kontos war schneller: dessen Schlüssel gelten.
        return await ReadOwnRowAsync(db, conn, null, ct) ?? throw new AccessRevokedException();
    }

    /// <summary>Downgrade-Schutz: Ab einem Glied mit <see cref="KeyChain.PostQuantumRequired"/> nur hybrid verpackte Team-Schlüssel annehmen.</summary>
    private static void RequireHybridWrap(List<KeyChainLink> chain, int generation, byte[] wrapped)
    {
        if (chain.Find(l => l.Generation == generation) is { PostQuantum: true } && !TeamCrypto.IsHybridWrap(wrapped))
            throw new TeamKeyChangedException("Der Team-Schlüssel ist für dich nur klassisch verpackt, obwohl diese Datenquelle quantensichere " +
                "Verpackung verlangt. Jemand mit Zugriff auf die Datenbank hat ihn möglicherweise ausgetauscht. IT-Desk verbindet sich deshalb nicht.");
    }

    private sealed record UserKeyRow(string Login, byte[] PublicKey, byte[]? Kem, byte[]? Proof, string? ProofBy, byte[]? Attest, byte[] VaultKey, int Generation);

    private enum KeyTrust
    {
        /// <summary>Keine gültige Bestätigung eines Administrators.</summary>
        Invalid,
        /// <summary>Nur der X25519-Schlüssel ist bestätigt (Konto noch nicht umgestellt).</summary>
        Classic,
        /// <summary>X25519 bestätigt, ML-KEM vom Benutzer über den Team-Schlüssel bestätigt: hybride Bestätigung fehlt noch.</summary>
        HybridPending,
        /// <summary>X25519 und ML-KEM von einem Administrator bestätigt.</summary>
        Hybrid,
    }

    private static async Task<List<UserKeyRow>> ReadUserKeysAsync(DbConnection conn, DbTransaction tx, CancellationToken ct)
    {
        var list = new List<UserKeyRow>();
        await using var cmd = ServerBackend.Command(conn, tx,
            "SELECT login, public_key, kem_key, key_proof, key_proof_by, kem_attest, vault_key, key_generation FROM itdesk.users ORDER BY login");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new UserKeyRow(r.GetString(0), r.GetFieldValue<byte[]>(1), r.IsDBNull(2) ? null : r.GetFieldValue<byte[]>(2),
                r.IsDBNull(3) ? null : r.GetFieldValue<byte[]>(3), r.IsDBNull(4) ? null : r.GetString(4),
                r.IsDBNull(5) ? null : r.GetFieldValue<byte[]>(5), r.GetFieldValue<byte[]>(6), r.GetInt32(7)));
        return list;
    }

    private static KeyTrust Trust(AdminRoster roster, UserKeyRow u, Vault team, int generation)
    {
        if (u.Kem is not null && UserKeyProof.Check(roster, u.ProofBy, u.Proof, u.Login, u.PublicKey, u.Kem)) return KeyTrust.Hybrid;
        if (!UserKeyProof.Check(roster, u.ProofBy, u.Proof, u.Login, u.PublicKey)) return KeyTrust.Invalid;
        if (u.Kem is null || u.Attest is null) return KeyTrust.Classic;
        return TeamCrypto.CheckKemAttestation(team, generation, u.Login, u.PublicKey, u.Kem, u.Attest) ? KeyTrust.HybridPending : KeyTrust.Classic;
    }

    /// <summary>
    /// Umstieg auf die quantensicheren Verfahren, ausgeführt bei der Anmeldung eines bestätigten Administrators:
    /// <list type="number">
    /// <item>Eigenen Wechsel auf den hybriden Signaturschlüssel ins Administrator-Log eintragen (mit dem bisherigen Schlüssel
    ///   unterschrieben) und die eigenen Bestätigungen hybrid erneuern.</item>
    /// <item>Benutzer, die ihren ML-KEM-Schlüssel über den Team-Schlüssel bestätigt haben, hybrid bestätigen und ihren
    ///   Team-Schlüssel hybrid neu verpacken.</item>
    /// <item>Haben alle Benutzer quantensichere Schlüssel, einmal den Team-Schlüssel wechseln: Die neue Generation ist nur noch
    ///   hybrid verpackt und mit <see cref="KeyChain.PostQuantumRequired"/> markiert. Erst damit sind alte, klassisch verpackte
    ///   Kopien des Team-Schlüssels (etwa in Datenbank-Sicherungen) für neue Daten wertlos.</item>
    /// </list>
    /// </summary>
    private async Task MaintainPostQuantumAsync(CancellationToken ct)
    {
        if (Legacy || !IsConfirmedAdmin || _userKey.SigningPublicKey is null || _outdated is not null) return;
        var rotate = await RunAsync(Mode.Exclusive, async (conn, tx) =>
        {
            var history = CheckAdmins(await ReadAdminLogAsync(conn, tx, ct), _admins?.Head);
            if (history is null || history.Current.KeyOf(Login) is not { } logged) return false;
            var roster = history.Current;
            if (!logged.AsSpan().SequenceEqual(_userKey.SigningPublicKey))
            {
                // Nur der Wechsel klassisch → hybrid mit gleichem Ed25519-Teil; alles andere prüft AdminLog.Append.
                if (HybridSignature.IsHybridKey(logged) || !HybridSignature.IsHybridKey(_userKey.SigningPublicKey)) return false;
                var before = roster;
                roster = await AppendAdminAsync(conn, tx, roster, AdminAction.Rekey, Login, _userKey.SigningPublicKey, ct);
                await ResignProofsAsync(conn, tx, before, Login, ct);
            }

            var pending = 0;
            foreach (var u in await ReadUserKeysAsync(conn, tx, ct))
            {
                if (u.Generation != _keyGeneration) { pending++; continue; }
                switch (Trust(roster, u, _vault, _keyGeneration))
                {
                    case KeyTrust.HybridPending:
                        await SetKeyProofAsync(conn, tx, u.Login, UserKeyProof.Sign(_userKey, u.Login, u.PublicKey, u.Kem), Login, ct);
                        await SetVaultKeyAsync(conn, tx, u.Login, TeamCrypto.WrapVaultFor(_vault, u.PublicKey, u.Kem, u.Login), ct);
                        break;
                    case KeyTrust.Hybrid:
                        if (!TeamCrypto.IsHybridWrap(u.VaultKey))
                            await SetVaultKeyAsync(conn, tx, u.Login, TeamCrypto.WrapVaultFor(_vault, u.PublicKey, u.Kem, u.Login), ct);
                        break;
                    default:
                        pending++;
                        break;
                }
            }
            var link = (await ReadChainAsync(conn, tx, ct)).Find(l => l.Generation == _keyGeneration);
            return pending == 0 && link is { PostQuantum: false } && roster.AllHybrid;
        }, ct);

        if (rotate)
        {
            await RotateKeyAsync(null, ct);
            RaiseNotice("Alle Benutzer haben jetzt quantensichere Schlüssel. Der Team-Schlüssel wurde dafür einmal gewechselt und ist ab jetzt " +
                "nur noch hybrid (X25519 + ML-KEM-768) verpackt. Ältere Datenbank-Sicherungen enthalten weiterhin den alten, klassisch verpackten Schlüssel.");
        }
    }

    private async Task SetVaultKeyAsync(DbConnection conn, DbTransaction tx, string login, byte[] wrapped, CancellationToken ct)
    {
        await using var cmd = ServerBackend.Command(conn, tx, "UPDATE itdesk.users SET vault_key = @v WHERE login = @l AND key_generation = @g");
        ServerBackend.Add(cmd, "v", wrapped, DbType.Binary);
        ServerBackend.Add(cmd, "l", login, DbType.String);
        ServerBackend.Add(cmd, "g", _keyGeneration, DbType.Int32);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Entfernt einen Administrator aus dem Log (falls er drinsteht) und erneuert seine Bestätigungen.</summary>
    private async Task<AdminRoster> DropAdminAsync(DbConnection conn, DbTransaction tx, AdminRoster roster, string login, CancellationToken ct)
    {
        if (!roster.IsAdmin(login)) return roster;
        var next = await AppendAdminAsync(conn, tx, roster, AdminAction.Remove, login, null, ct);
        await ResignProofsAsync(conn, tx, roster, login, ct);
        return next;
    }

    private static ConflictException Conflict(string name) =>
        new($"„{name}“ wurde inzwischen von jemand anderem geändert oder gelöscht. Die Ansicht wird neu geladen – bitte die Änderung danach erneut vornehmen.");

    // ───────────────────────────── Lokale Kopie lesen ─────────────────────────────

    private Task<T> ReadAsync<T>(Func<T> read, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() =>
        {
            lock (_cacheLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return read();
            }
        }, ct);
    }

    public Task<IReadOnlyList<Folder>> GetFoldersAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Folder>>(() => _cache.ReadAll(LocalCache.Folders)
            .Select(r => _codec.DecodeFolder(r.Id, r.Parent, r.Version, r.UpdatedAt, r.Data)).ToList(), ct);

    public Task<IReadOnlyList<Entry>> GetEntriesAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Entry>>(() => _cache.ReadAll(LocalCache.Entries)
            .Select(r => _codec.DecodeEntry(r.Id, r.Parent, r.Version, r.UpdatedAt, r.Data, r.Secret is not null, r.Otp is not null)).ToList(), ct);

    public Task<string?> GetPasswordAsync(Guid entryId, CancellationToken ct = default) =>
        ReadAsync(() => _cache.Get(LocalCache.Entries, entryId) is { Deleted: false, Secret: { } s } ? _codec.DecodeSecret(entryId, s) : null, ct);

    public Task<string?> GetOtpAsync(Guid entryId, CancellationToken ct = default) =>
        ReadAsync(() => _cache.Get(LocalCache.Entries, entryId) is { Deleted: false, Otp: { } o } ? _codec.DecodeOtp(entryId, o) : null, ct);

    public Task<IReadOnlyList<SshKey>> GetSshKeysAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<SshKey>>(() => _cache.ReadAll(LocalCache.Objects, RecordCodec.KindSshKey)
            .Select(r =>
            {
                var key = _codec.DecodeSshKey(r.Id, r.Version, r.UpdatedAt, r.Data, r.Secret is not null);
                key.FolderId = r.Parent;
                return key;
            }).ToList(), ct);

    public Task<SshKeySecret?> GetSshKeySecretAsync(Guid keyId, CancellationToken ct = default) =>
        ReadAsync(() => _cache.Get(LocalCache.Objects, keyId) is { Deleted: false, Kind: RecordCodec.KindSshKey, Secret: { } s }
            ? _codec.DecodeSshKeySecret(keyId, s) : null, ct);

    public Task<IReadOnlyList<Attachment>> GetAttachmentsAsync(Guid entryId, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<Attachment>>(() => _cache.ReadAll(LocalCache.Objects, RecordCodec.KindAttachment)
            .Select(r => _codec.DecodeAttachment(r.Id, r.Version, r.UpdatedAt, r.Data))
            .Where(a => a.EntryId == entryId)
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList(), ct);

    public Task<byte[]?> GetAttachmentContentAsync(Guid attachmentId, CancellationToken ct = default) =>
        ReadAsync(() => _cache.Get(LocalCache.Objects, attachmentId) is { Deleted: false, Kind: RecordCodec.KindAttachment, Secret: { } s }
            ? _codec.DecodeAttachmentContent(attachmentId, s) : null, ct);

    public Task<IReadOnlyList<HighlightSet>> GetHighlightSetsAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<HighlightSet>>(() => _cache.ReadAll(LocalCache.Objects, RecordCodec.KindHighlight)
            .Select(r => _codec.DecodeHighlightSet(r.Id, r.Version, r.UpdatedAt, r.Data)).ToList(), ct);

    // ───────────────────────────── Ändern ─────────────────────────────

    /// <summary>
    /// Schreibt Änderungen in die lokale Kopie (vorgemerkt) und überträgt sie online sofort. Offline bleibt die Änderung
    /// vorgemerkt und wird nach dem Wiederverbinden übertragen. Bei einem Konflikt (online) gilt der Server-Stand.
    /// </summary>
    private async Task WriteAsync(Func<List<(CacheRow Row, long Base)>> build, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireEdit();
        List<(CacheRow Row, long Base)> rows;
        lock (_cacheLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            rows = build();
            if (rows.Count > 0) _cache.WriteLocal(rows);
        }
        StateChanged?.Invoke();
        if (rows.Count == 0) return;
        if (Volatile.Read(ref _deferrals) > 0) return; // geht gesammelt mit ISyncDeferral.CompleteAsync raus
        if (_state == DataSourceState.Offline)
        {
            KickSync(); // im Hintergrund versuchen – blockiert die Oberfläche nicht
            return;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_disposed) return;
            await SyncCoreAsync(rows.Select(r => (r.Row.Table, r.Row.Id)).ToHashSet(), ct);
        }
        catch (Exception ex) when (_db.IsConnectionProblem(ex))
        {
            SetState(DataSourceState.Offline); // Änderung bleibt vorgemerkt
        }
        catch (Exception ex)
        {
            throw _db.Translate(ex);
        }
        finally
        {
            _gate.Release();
            StateChanged?.Invoke();
        }
    }

    /// <summary>Ordnerberechtigung „nur lesen“ früh und verständlich melden (der Server lehnt es ohnehin ab). Aufrufer hält <see cref="_cacheLock"/>.</summary>
    private void RequireWritableFolder(Guid? folderId)
    {
        if (folderId is { } id && _readOnlyFolders.Contains(id))
            throw new DataSourceException($"Im Ordner „{NameOf(_cache.Get(LocalCache.Folders, id)) ?? "?"}“ hast du nur Leserechte (Ordnerberechtigung).");
    }

    /// <summary>Darf der Benutzer im Ordner ändern (Rolle und Ordnerberechtigung)? <c>null</c> = oberste Ebene.</summary>
    public bool CanEditIn(Guid? folderId)
    {
        if (!CanEdit) return false;
        if (folderId is null) return true;
        lock (_cacheLock) return !_readOnlyFolders.Contains(folderId.Value);
    }

    /// <summary>Lokalen Stand prüfen: Die Oberfläche darf nur auf dem aktuellen Stand der Kopie aufbauen.</summary>
    private CacheRow? CheckFresh(string table, Guid id, long version, string name)
    {
        var cached = _cache.Get(table, id);
        if (version == 0 ? cached is not null : cached is null || cached.Deleted || cached.Version != version) throw Conflict(name);
        return cached;
    }

    public async Task SaveFolderAsync(Folder folder, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folder.Name)) throw new ArgumentException("Der Ordner braucht einen Namen.");
        if (folder.ParentId == folder.Id) throw new ArgumentException("Ein Ordner kann nicht in sich selbst liegen.");
        var restore = Snapshot(folder);
        try
        {
            await WriteAsync(() =>
            {
                var prev = folder.Version;
                RequireWritableFolder(folder.Id);
                RequireWritableFolder(folder.ParentId);
                CheckFresh(LocalCache.Folders, folder.Id, prev, folder.Name);
                _codec.Touch(folder);
                return [(new CacheRow(LocalCache.Folders, folder.Id, folder.ParentId, null, folder.Version, folder.UpdatedAt, false,
                    _codec.EncodeFolder(folder), null, null), prev)];
            }, ct);
        }
        catch
        {
            restore();
            throw;
        }
    }

    public Task DeleteFolderAsync(Guid folderId, CancellationToken ct = default) =>
        WriteAsync(() =>
        {
            // Der Ordner selbst zuerst (der Server löscht beim Übertragen alles darunter mit und prüft dabei die
            // Ordnerberechtigungen), dann Unterordner von außen nach innen, zuletzt die Sitzungen. Lehnt der Server den Ordner
            // ab, werden die übrigen Löschungen darunter ebenfalls verworfen (siehe PushAsync) – nichts wird halb gelöscht.
            var (folders, entries) = _cache.Subtree(folderId);
            foreach (var f in folders) RequireWritableFolder(f.Id);
            var parents = folders.ToDictionary(f => f.Id, f => f.Parent);
            int Depth(Guid id)
            {
                var d = 0;
                for (var p = parents.GetValueOrDefault(id); p is { } pid && pid != folderId && parents.ContainsKey(pid) && d < 1000; p = parents.GetValueOrDefault(pid)) d++;
                return id == folderId ? -1 : d;
            }
            var list = new List<(CacheRow, long)>();
            var attachments = AttachmentRowsOf(entries.Select(e => e.Id).ToHashSet());
            foreach (var row in folders.OrderBy(f => Depth(f.Id)).Concat(entries).Concat(attachments))
                if (Tombstone(row) is { } t) list.Add(t);
            return list;
        }, ct);

    public async Task SaveEntryAsync(Entry entry, PasswordChange password, PasswordChange otp = default, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(entry.Name)) throw new ArgumentException("Die Sitzung braucht einen Namen.");
        if (entry.JumpHostId == entry.Id) throw new ArgumentException("Eine Sitzung kann nicht ihr eigener Jump-Host sein.");
        var restore = Snapshot(entry);
        try
        {
            await WriteAsync(() =>
            {
                var prev = entry.Version;
                var cached = CheckFresh(LocalCache.Entries, entry.Id, prev, entry.Name);
                RequireWritableFolder(entry.FolderId);
                RequireWritableFolder(cached?.Parent);
                _codec.Touch(entry);
                var secret = password.Kind switch
                {
                    PasswordChangeKind.Set => _codec.EncodeSecret(entry.Id, password.Value),
                    PasswordChangeKind.Clear => null,
                    _ => cached?.Secret,
                };
                var otpBlob = otp.Kind switch
                {
                    PasswordChangeKind.Set => _codec.EncodeOtp(entry.Id, otp.Value),
                    PasswordChangeKind.Clear => null,
                    _ => cached?.Otp,
                };
                var rows = new List<(CacheRow, long)>
                {
                    (new CacheRow(LocalCache.Entries, entry.Id, entry.FolderId, null, entry.Version, entry.UpdatedAt, false,
                        _codec.EncodeEntry(entry), secret, otpBlob), prev),
                };
                // Verschoben: Anhänge wandern mit, damit für sie die Berechtigungen des neuen Ordners gelten.
                if (cached is not null && cached.Parent != entry.FolderId)
                    foreach (var a in AttachmentRowsOf([entry.Id]))
                        rows.Add((a with { Parent = entry.FolderId, Version = a.Version + 1, UpdatedAt = DateTimeOffset.UtcNow },
                            _cache.BaseVersion(a.Table, a.Id) ?? a.Version));
                return rows;
            }, ct);
        }
        catch
        {
            restore();
            throw;
        }
        RecordCodec.ApplySecretFlags(entry, password, otp);
    }

    public Task DeleteEntryAsync(Guid entryId, CancellationToken ct = default) =>
        WriteAsync(() =>
        {
            if (_cache.Get(LocalCache.Entries, entryId) is not { Deleted: false } row) return [];
            RequireWritableFolder(row.Parent);
            var list = new List<(CacheRow, long)>();
            foreach (var r in AttachmentRowsOf([entryId]).Prepend(row))
                if (Tombstone(r) is { } t) list.Add(t);
            return list;
        }, ct);

    /// <summary>Anhänge (Cache-Zeilen) der angegebenen Sitzungen. Aufrufer hält <see cref="_cacheLock"/>.</summary>
    private List<CacheRow> AttachmentRowsOf(HashSet<Guid> entryIds) =>
        entryIds.Count == 0 ? [] : _cache.ReadAll(LocalCache.Objects, RecordCodec.KindAttachment)
            .Where(r => entryIds.Contains(_codec.DecodeAttachment(r.Id, r.Version, r.UpdatedAt, r.Data).EntryId))
            .ToList();

    public async Task SaveAttachmentAsync(Attachment attachment, byte[]? content, CancellationToken ct = default)
    {
        RecordCodec.ValidateAttachment(attachment, content, attachment.Version != 0);
        var restore = Snapshot(attachment);
        try
        {
            await WriteAsync(() =>
            {
                var prev = attachment.Version;
                var cached = CheckFresh(LocalCache.Objects, attachment.Id, prev, attachment.Name);
                if (_cache.Get(LocalCache.Entries, attachment.EntryId) is not { Deleted: false } entry)
                    throw new ArgumentException("Die Sitzung zu diesem Anhang gibt es nicht (mehr).");
                RequireWritableFolder(entry.Parent);
                _codec.Touch(attachment);
                var blob = content is null ? cached?.Secret : _codec.EncodeAttachmentContent(attachment.Id, content);
                return [(new CacheRow(LocalCache.Objects, attachment.Id, entry.Parent, RecordCodec.KindAttachment, attachment.Version,
                    attachment.UpdatedAt, false, _codec.EncodeAttachment(attachment), blob, null), prev)];
            }, ct);
        }
        catch
        {
            restore();
            throw;
        }
    }

    public Task DeleteAttachmentAsync(Guid attachmentId, CancellationToken ct = default) =>
        DeleteObjectAsync(attachmentId, RecordCodec.KindAttachment, ct);

    public async Task SaveSshKeyAsync(SshKey key, SshKeySecret? secret, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key.Name)) throw new ArgumentException("Der Schlüssel braucht einen Namen.");
        if (secret is null && key.Version == 0) throw new ArgumentException("Für einen neuen Schlüssel fehlt der private Schlüssel.");
        var restore = Snapshot(key);
        var hadPassphrase = key.HasPassphrase;
        try
        {
            await WriteAsync(() =>
            {
                var prev = key.Version;
                var cached = CheckFresh(LocalCache.Objects, key.Id, prev, key.Name);
                if (secret is not null) key.HasPassphrase = !string.IsNullOrEmpty(secret.Passphrase);
                _codec.Touch(key);
                var secretBlob = secret is null ? cached?.Secret : _codec.EncodeSshKeySecret(key.Id, secret);
                return [(new CacheRow(LocalCache.Objects, key.Id, key.FolderId, RecordCodec.KindSshKey, key.Version, key.UpdatedAt, false,
                    _codec.EncodeSshKey(key), secretBlob, null), prev)];
            }, ct);
        }
        catch
        {
            restore();
            key.HasPassphrase = hadPassphrase;
            throw;
        }
    }

    public Task DeleteSshKeyAsync(Guid keyId, CancellationToken ct = default) => DeleteObjectAsync(keyId, RecordCodec.KindSshKey, ct);

    public async Task SaveHighlightSetAsync(HighlightSet set, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(set.Name)) throw new ArgumentException("Das Regelset braucht einen Namen.");
        if (set.IsPersonal) throw new ArgumentException("Persönliche Regelsets werden lokal gespeichert, nicht in der Datenquelle.");
        var restore = Snapshot(set);
        try
        {
            await WriteAsync(() =>
            {
                var list = new List<(CacheRow, long)>();
                var prev = set.Version;
                CheckFresh(LocalCache.Objects, set.Id, prev, set.Name);
                if (set.IsDefault)
                {
                    // Nur ein Standard: bei den anderen Sets das Kennzeichen entfernen.
                    foreach (var row in _cache.ReadAll(LocalCache.Objects, RecordCodec.KindHighlight).Where(r => r.Id != set.Id))
                    {
                        var other = _codec.DecodeHighlightSet(row.Id, row.Version, row.UpdatedAt, row.Data);
                        if (!other.IsDefault) continue;
                        var otherPrev = other.Version;
                        other.IsDefault = false;
                        _codec.Touch(other);
                        list.Add((new CacheRow(LocalCache.Objects, other.Id, null, RecordCodec.KindHighlight, other.Version, other.UpdatedAt, false,
                            _codec.EncodeHighlightSet(other), null, null), otherPrev));
                    }
                }
                _codec.Touch(set);
                list.Add((new CacheRow(LocalCache.Objects, set.Id, null, RecordCodec.KindHighlight, set.Version, set.UpdatedAt, false,
                    _codec.EncodeHighlightSet(set), null, null), prev));
                return list;
            }, ct);
        }
        catch
        {
            restore();
            throw;
        }
    }

    public Task DeleteHighlightSetAsync(Guid setId, CancellationToken ct = default) => DeleteObjectAsync(setId, RecordCodec.KindHighlight, ct);

    private Task DeleteObjectAsync(Guid id, string kind, CancellationToken ct) =>
        WriteAsync(() => _cache.Get(LocalCache.Objects, id) is { Deleted: false } row && row.Kind == kind && Tombstone(row) is { } t ? [t] : [], ct);

    /// <summary>
    /// Löschung vormerken. Was nur lokal existiert (noch nie übertragen), wird direkt entfernt – dann <c>null</c>.
    /// </summary>
    private (CacheRow, long)? Tombstone(CacheRow row)
    {
        var baseVersion = _cache.BaseVersion(row.Table, row.Id) ?? row.Version;
        if (baseVersion == 0)
        {
            _cache.ReplaceFromServer(null, row.Table, row.Id);
            return null;
        }
        return (row with { Deleted = true, Version = row.Version + 1, UpdatedAt = DateTimeOffset.UtcNow, Secret = null, Otp = null }, baseVersion);
    }

    // ───────────────────────────── Abgleich ─────────────────────────────

    public ISyncDeferral DeferSync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Interlocked.Increment(ref _deferrals);
        return new SyncDeferral(this);
    }

    /// <summary>
    /// Alles Vorgemerkte in einem Vorgang senden (eine Server-Transaktion statt einer je Änderung).
    /// Verbindungsprobleme: offline, die Änderungen bleiben vorgemerkt. Konflikte werden wie im Hintergrund-Abgleich gemeldet.
    /// Kam nicht alles an, wirft es <see cref="SyncIncompleteException"/>, damit niemand einen falschen Erfolg meldet.
    /// </summary>
    private async Task FlushDeferredAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_workOffline) return; // bewusst offline: Vorgemerktes geht beim Zurückschalten raus, das ist kein Fehler
        if (_state == DataSourceState.Offline)
        {
            KickSync();
            throw Unsent(null);
        }
        await _gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _flushDiscards = 0;
            await SyncCoreAsync(null, ct);
            if (_flushDiscards > 0)
                throw new SyncIncompleteException($"{_flushDiscards} Änderung(en) hat der Server nicht übernommen. Die Hinweise nennen, welche und warum.");
            if (PendingCount() > 0) throw Unsent(null);
        }
        catch (ClientTooOldException tooOld)
        {
            MarkOutdated(tooOld);
            throw;
        }
        catch (Exception ex) when (_db.IsConnectionProblem(ex))
        {
            SetState(DataSourceState.Offline); // bleibt vorgemerkt
            throw Unsent(ex);
        }
        catch (Exception ex) when (ex is not AccessRevokedException and not OperationCanceledException)
        {
            throw _db.Translate(ex);
        }
        finally
        {
            _gate.Release();
            StateChanged?.Invoke();
        }
    }

    /// <summary>Beim gebündelten Abschluss verworfene Änderungen (abgelehnt oder Konflikt ohne Kopie).</summary>
    private int _flushDiscards;

    private int PendingCount()
    {
        lock (_cacheLock) return _disposed ? 0 : _cache.PendingCount;
    }

    private SyncIncompleteException Unsent(Exception? inner) =>
        new($"Die Verbindung zum Server ist weg. {PendingCount()} Änderung(en) sind noch nicht übertragen. Sie bleiben vorgemerkt " +
            "und gehen raus, sobald die Verbindung wieder steht.", inner);

    private sealed class SyncDeferral(ServerDataSource owner) : ISyncDeferral
    {
        private int _ended;

        public async Task CompleteAsync(CancellationToken ct = default)
        {
            End();
            await owner.FlushDeferredAsync(ct);
        }

        public ValueTask DisposeAsync()
        {
            if (End() && Volatile.Read(ref owner._deferrals) == 0 && !owner._disposed) owner.KickSync();
            return ValueTask.CompletedTask;
        }

        /// <summary>Zählt genau einmal herunter; true, wenn dieser Aufruf es war.</summary>
        private bool End()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 1) return false;
            Interlocked.Decrement(ref owner._deferrals);
            return true;
        }
    }

    /// <summary>Jetzt abgleichen: ausstehende Änderungen senden, Neues holen. Wirft bei Verbindungsproblemen eine <see cref="DataSourceException"/>.</summary>
    public Task SyncNowAsync(CancellationToken ct = default)
    {
        ThrowIfWorkingOffline();
        return SyncLockedAsync(raise: true, ct);
    }

    private async Task<int> SyncLockedAsync(bool raise, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfOutdated();
        int changes;
        await _gate.WaitAsync(ct);
        try
        {
            if (_disposed) return 0;
            Interlocked.Exchange(ref _syncQueued, 0);
            changes = await SyncCoreAsync(null, ct);
        }
        catch (ClientTooOldException tooOld)
        {
            MarkOutdated(tooOld);
            throw;
        }
        catch (Exception ex) when (_db.IsConnectionProblem(ex))
        {
            SetState(DataSourceState.Offline);
            throw _db.Translate(ex);
        }
        catch (AccessRevokedException)
        {
            SetState(DataSourceState.Offline);
            RemoteChanged?.Invoke();
            throw;
        }
        catch (Exception ex)
        {
            throw _db.Translate(ex);
        }
        finally
        {
            _gate.Release();
        }
        if (raise && changes > 0) RemoteChanged?.Invoke();
        return changes;
    }

    /// <summary>Abgleich im Hintergrund anstoßen (mehrfache Aufrufe werden zusammengefasst).</summary>
    private void KickSync()
    {
        if (_disposed || _workOffline || _outdated is not null || Interlocked.Exchange(ref _syncQueued, 1) == 1) return;
        _ = Task.Run(() => BackgroundSyncAsync(_cts.Token));
    }

    private async Task BackgroundSyncAsync(CancellationToken ct)
    {
        try
        {
            await SyncLockedAsync(raise: true, ct);
            _lastNotice = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) when (_state == DataSourceState.Offline && ex is not AccessRevokedException) { /* weiter offline */ }
        catch (Exception ex)
        {
            if (ex.Message != _lastNotice) RaiseNotice(_lastNotice = ex.Message);
        }
    }

    /// <summary>
    /// Sendet vorgemerkte Änderungen und holt danach alles, was sich seit dem letzten Abruf geändert hat.
    /// Aufrufer hält <see cref="_gate"/>. <paramref name="interactive"/>: gerade vom Benutzer geänderte Zeilen – bei Konflikt
    /// oder Ablehnung wird für sie eine Ausnahme geworfen statt eines Hinweises.
    /// </summary>
    private async Task<int> SyncCoreAsync(HashSet<(string Table, Guid Id)>? interactive, CancellationToken ct)
    {
        var changes = 0;
        Exception? error = null;
        await using (var conn = await _db.OpenAsync(ct))
        {
            for (var pass = 0; pass < 3 && (interactive is not null || Volatile.Read(ref _deferrals) == 0); pass++)
            {
                int pending;
                lock (_cacheLock) pending = _cache.PendingCount;
                if (pending == 0) break;
                var (pushChanges, pushError, copies) = await PushAsync(conn, interactive, ct);
                changes += pushChanges;
                error ??= pushError;
                if (!copies) break; // Konflikt-Kopien gleich mit übertragen
            }
            changes += await PullAsync(conn, ct);
        }
        SetState(DataSourceState.Online);
        StateChanged?.Invoke();
        if (error is not null) throw error;
        return changes;
    }

    private async Task<(int Changes, Exception? Error, bool Copies)> PushAsync(DbConnection conn, HashSet<(string, Guid)>? interactive, CancellationToken ct)
    {
        var done = new List<PendingRow>();
        var conflicts = new List<(PendingRow P, CacheRow? Server)>();
        var rejected = new List<(PendingRow P, CacheRow? Server, Exception Error)>();
        await using (var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            await _db.LockVaultAsync(conn, tx, exclusive: false, ct);
            await EnsureCurrentKeyAsync(conn, tx, ct); // erst danach laden: nach einem Schlüsselwechsel ist die Kopie umgeschlüsselt
            List<PendingRow> pending;
            lock (_cacheLock) pending = _cache.Pending();
            var refusedFolders = new Dictionary<Guid, Exception>(); // abgelehnte Ordner-Löschungen
            foreach (var p in pending)
            {
                if (p.Row.Deleted && refusedFolders.Count > 0 && RefusedAncestor(p.Row, refusedFolders) is { } refused)
                {
                    // Liegt unter einem Ordner, dessen Löschung der Server abgelehnt hat → mit verwerfen.
                    rejected.Add((p, await FetchRowAsync(conn, tx, p.Row.Table, p.Row.Id, ct), refused));
                    continue;
                }
                await tx.SaveAsync("row", ct);
                try
                {
                    if (await PushRowAsync(conn, tx, p, ct)) done.Add(p);
                    else
                    {
                        var server = await FetchRowAsync(conn, tx, p.Row.Table, p.Row.Id, ct);
                        // Schon angekommen (z. B. Verbindung riss beim letzten Commit ab)?
                        if (server is not null && server.Version == p.Row.Version && server.Deleted == p.Row.Deleted && server.Data.AsSpan().SequenceEqual(p.Row.Data))
                            done.Add(p);
                        else
                            conflicts.Add((p, server));
                    }
                    await tx.ReleaseAsync("row", ct);
                }
                catch (Exception ex) when (_db.IsServerError(ex) && !_db.IsConnectionProblem(ex))
                {
                    await tx.RollbackAsync("row", ct);
                    rejected.Add((p, await FetchRowAsync(conn, tx, p.Row.Table, p.Row.Id, ct), ex));
                    if (p.Row.Table == LocalCache.Folders && p.Row.Deleted) refusedFolders[p.Row.Id] = ex;
                }
            }
            await tx.CommitAsync(ct);
        }

        Exception? error = null;
        var changes = 0;
        var copies = false;
        var notices = new List<string>();
        lock (_cacheLock)
        {
            foreach (var p in done) _cache.Pushed(p.Row.Table, p.Row.Id, p.Row.Version);
            foreach (var (p, server) in conflicts)
            {
                changes++;
                var name = NameOf(p.Row) ?? NameOf(server) ?? "Datensatz";
                if (interactive?.Contains((p.Row.Table, p.Row.Id)) == true)
                {
                    _cache.ReplaceFromServer(server, p.Row.Table, p.Row.Id);
                    error ??= Conflict(name);
                }
                else if (p.Row.Table == LocalCache.Entries && !p.Row.Deleted && ConflictCopy(p.Row) is { } copyName)
                {
                    _cache.ReplaceFromServer(server, p.Row.Table, p.Row.Id);
                    copies = true;
                    notices.Add($"„{name}“ wurde gleichzeitig von jemand anderem geändert. Deine Fassung liegt als „{copyName}“ daneben.");
                }
                else
                {
                    _cache.ReplaceFromServer(server, p.Row.Table, p.Row.Id);
                    _flushDiscards++;
                    notices.Add(p.Row.Deleted
                        ? $"„{name}“ wurde nicht gelöscht, weil es inzwischen von jemand anderem geändert wurde."
                        : $"Deine Änderung an „{name}“ wurde verworfen, weil es inzwischen von jemand anderem geändert wurde.");
                }
            }
            foreach (var (p, server, ex) in rejected)
            {
                changes++;
                var name = NameOf(p.Row) ?? NameOf(server) ?? "Datensatz";
                _cache.ReplaceFromServer(server, p.Row.Table, p.Row.Id);
                var translated = _db.Translate(ex);
                if (interactive?.Contains((p.Row.Table, p.Row.Id)) == true) error ??= translated;
                else
                {
                    _flushDiscards++;
                    notices.Add($"Die Änderung an „{name}“ wurde vom Server abgelehnt und verworfen: {translated.Message}");
                }
            }
        }
        foreach (var n in notices) RaiseNotice(n);
        return (changes, error, copies);
    }

    /// <summary>Fehler des nächsten abgelehnten Ordners oberhalb dieser Zeile (laut lokaler Kopie), sonst null.</summary>
    private Exception? RefusedAncestor(CacheRow row, Dictionary<Guid, Exception> refused)
    {
        lock (_cacheLock)
        {
            var parent = row.Parent;
            for (var depth = 0; parent is { } id && depth < 1000; depth++)
            {
                if (refused.TryGetValue(id, out var ex)) return ex;
                parent = _cache.Get(LocalCache.Folders, id)?.Parent;
            }
            return null;
        }
    }

    private async Task<bool> PushRowAsync(DbConnection conn, DbTransaction tx, PendingRow p, CancellationToken ct)
    {
        var r = p.Row;
        var sql = p.BaseVersion == 0 ? _db.InsertRowSql(r.Table) : r.Table switch
        {
            LocalCache.Folders => "UPDATE itdesk.folders SET parent_id = @parent, version = @ver, updated_at = @ts, deleted = @del, data = @data WHERE id = @id AND version = @base",
            LocalCache.Entries => "UPDATE itdesk.entries SET folder_id = @parent, version = @ver, updated_at = @ts, deleted = @del, data = @data, secret = @secret, otp = @otp WHERE id = @id AND version = @base",
            _ => "UPDATE itdesk.objects SET folder_id = @parent, version = @ver, updated_at = @ts, deleted = @del, data = @data, secret = @secret WHERE id = @id AND kind = @kind AND version = @base",
        };
        await using var cmd = ServerBackend.Command(conn, tx, sql);
        ServerBackend.Add(cmd, "id", r.Id, DbType.Guid);
        ServerBackend.Add(cmd, "parent", r.Parent, DbType.Guid);
        if (r.Table == LocalCache.Objects) ServerBackend.Add(cmd, "kind", r.Kind, DbType.String);
        ServerBackend.Add(cmd, "ver", r.Version, DbType.Int64);
        if (p.BaseVersion != 0) ServerBackend.Add(cmd, "base", p.BaseVersion, DbType.Int64);
        ServerBackend.Add(cmd, "ts", r.UpdatedAt.ToUniversalTime(), DbType.DateTimeOffset);
        ServerBackend.Add(cmd, "del", r.Deleted, DbType.Boolean);
        ServerBackend.Add(cmd, "data", r.Data, DbType.Binary);
        if (r.Table != LocalCache.Folders) ServerBackend.Add(cmd, "secret", r.Secret, DbType.Binary);
        if (r.Table == LocalCache.Entries) ServerBackend.Add(cmd, "otp", r.Otp, DbType.Binary);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) return false;

        if (r.Table == LocalCache.Folders && r.Deleted)
        {
            // Was andere inzwischen in den Ordner gelegt haben, mit löschen (die lokale Kopie kennt es evtl. noch nicht).
            await using var sub = ServerBackend.Command(conn, tx, _db.DeleteSubtreeSql);
            ServerBackend.Add(sub, "id", r.Id, DbType.Guid);
            await sub.ExecuteNonQueryAsync(ct);
        }
        return true;
    }

    /// <summary>Holt alles, was sich seit dem letzten Abruf geändert hat (beim ersten Mal: alles).</summary>
    private async Task<int> PullAsync(DbConnection conn, CancellationToken ct)
    {
        (int? MaxOfflineDays, bool AllowPasswordManager) policy = default;
        List<BackupAlert>? alerts = null;
        BackupServiceAlert? serviceAlert = null;
        var rows = new List<CacheRow>();
        var readOnly = new HashSet<Guid>();
        string marker;
        string? since;
        long stamp;
        await using (var tx = await conn.BeginTransactionAsync(_db.SnapshotIsolation, ct))
        {
            // Marke zuerst: Alles mit Marke ≥ diesem Wert war im Schnappschuss evtl. noch nicht sichtbar → nächstes Mal erneut holen.
            marker = await _db.SyncMarkerAsync(conn, tx, ct);
            await EnsureCurrentKeyAsync(conn, tx, ct);
            // Ordnerberechtigungen: Hat sich die Sichtbarkeit verschoben (Stand acl_state), vollständig abrufen – nur so
            // verschwinden nicht mehr sichtbare Ordner und Sitzungen aus der lokalen Kopie.
            stamp = await ServerBackend.ScalarAsync<long>(conn, tx, "SELECT stamp FROM itdesk.acl_state WHERE id = 1", ct);
            var (lastStamp, lastMarker) = SplitMarker(_lastMarker);
            since = _forceFull || lastStamp != stamp ? null : lastMarker;
            await using (var ro = ServerBackend.Command(conn, tx, _db.ReadOnlyFoldersSql))
            await using (var rr = await ro.ExecuteReaderAsync(ct))
                while (await rr.ReadAsync(ct)) readOnly.Add(rr.GetGuid(0));
            foreach (var table in (string[])[LocalCache.Folders, LocalCache.Entries, LocalCache.Objects])
            {
                await using var cmd = ServerBackend.Command(conn, tx, _db.SelectRowsSql(table) + (since is null ? " WHERE deleted = @f" : " WHERE " + _db.ChangedSinceSql));
                if (since is null) ServerBackend.Add(cmd, "f", false, DbType.Boolean);
                else
                {
                    var p = cmd.CreateParameter();
                    p.ParameterName = "x";
                    p.Value = _db.MarkerValue(since);
                    cmd.Parameters.Add(p);
                }
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) rows.Add(ReadCacheRow(table, r));
            }
            policy = await ReadPolicyAsync(conn, tx, ct);
            serviceAlert = await ReadBackupServiceAsync(conn, tx, UtcNow, ct);
            if (IsAdmin) alerts = await ReadBackupAlertsAsync(conn, tx, ct);
            await tx.CommitAsync(ct);
        }
        if (alerts is { Count: > 0 }) BackupAlerts?.Invoke(alerts);
        if (serviceAlert is not null)
        {
            var key = $"{serviceAlert.Id}:{(serviceAlert.Overdue ? "overdue" : "fail")}";
            bool fresh;
            lock (_cacheLock)
            {
                fresh = _cache.BackupServiceSeen != key;
                if (fresh) _cache.BackupServiceSeen = key;
            }
            if (fresh) BackupServiceAlert?.Invoke(serviceAlert);
        }
        lock (_cacheLock)
        {
            _maxOfflineDays = policy.MaxOfflineDays;
            _allowPasswordManager = policy.AllowPasswordManager;
            if (alerts is not null) _cache.BackupSeen = alerts.Count > 0 ? alerts.Max(a => a.Id) : _cache.BackupSeen ?? _backupSeenMax;
            SealOffline();
            var changed = _cache.ApplyFromServer(rows, full: since is null);
            _cache.SyncMarker = _lastMarker = $"{stamp}@{marker}";
            _forceFull = false;
            if (!readOnly.SetEquals(_readOnlyFolders))
            {
                _readOnlyFolders = readOnly;
                _cache.ReadOnlyFolders = readOnly;
                changed++;
            }
            // Inkrementell zählt jede gemeldete Zeile: Eine zweite Instanz mit derselben lokalen Kopie hat sie evtl. schon eingetragen,
            // die Oberfläche dieser Instanz muss trotzdem neu laden.
            return since is null ? changed : rows.Count;
        }
    }

    /// <summary>Gespeicherte Marke „ACL-Stand@Abgleich-Marke“ zerlegen (ältere Kopien ohne ACL-Stand → vollständiger Abruf).</summary>
    private static (long? Stamp, string? Marker) SplitMarker(string? stored)
    {
        if (stored is null) return (null, null);
        var at = stored.IndexOf('@');
        return at > 0 && long.TryParse(stored.AsSpan(0, at), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var s)
            ? (s, stored[(at + 1)..]) : (null, null);
    }

    private static CacheRow ReadCacheRow(string table, DbDataReader r) => new(
        table,
        r.GetGuid(0),
        r.IsDBNull(1) ? null : r.GetGuid(1),
        r.IsDBNull(2) ? null : r.GetString(2),
        r.GetInt64(3),
        r.GetFieldValue<DateTimeOffset>(4),
        r.GetBoolean(5),
        r.GetFieldValue<byte[]>(6),
        r.IsDBNull(7) ? null : r.GetFieldValue<byte[]>(7),
        r.IsDBNull(8) ? null : r.GetFieldValue<byte[]>(8));

    private async Task<CacheRow?> FetchRowAsync(DbConnection conn, DbTransaction tx, string table, Guid id, CancellationToken ct)
    {
        await using var cmd = ServerBackend.Command(conn, tx, _db.SelectRowsSql(table) + " WHERE id = @id");
        ServerBackend.Add(cmd, "id", id, DbType.Guid);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadCacheRow(table, r) : null;
    }

    /// <summary>Name eines Datensatzes für Meldungen (null, falls nicht lesbar). Aufrufer hält <see cref="_cacheLock"/>.</summary>
    private string? NameOf(CacheRow? row)
    {
        if (row is null) return null;
        try
        {
            return row.Table switch
            {
                LocalCache.Folders => _codec.DecodeFolder(row.Id, row.Parent, row.Version, row.UpdatedAt, row.Data).Name,
                LocalCache.Entries => _codec.DecodeEntry(row.Id, row.Parent, row.Version, row.UpdatedAt, row.Data, false, false).Name,
                _ when row.Kind == RecordCodec.KindSshKey => _codec.DecodeSshKey(row.Id, row.Version, row.UpdatedAt, row.Data, false).Name,
                _ when row.Kind == RecordCodec.KindAttachment => _codec.DecodeAttachment(row.Id, row.Version, row.UpdatedAt, row.Data).Name,
                _ => _codec.DecodeHighlightSet(row.Id, row.Version, row.UpdatedAt, row.Data).Name,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Offline geänderte Sitzung, die inzwischen auch jemand anderes geändert hat, als Kopie behalten. Aufrufer hält <see cref="_cacheLock"/>.</summary>
    private string? ConflictCopy(CacheRow row)
    {
        try
        {
            var entry = _codec.DecodeEntry(row.Id, row.Parent, row.Version, row.UpdatedAt, row.Data, row.Secret is not null, row.Otp is not null);
            var id = Guid.CreateVersion7();
            var name = $"{entry.Name} (Konflikt {UserDisplayName ?? Login}, {DateTime.Now:dd.MM.yyyy HH:mm})";
            entry.Id = id;
            entry.Name = name;
            entry.Version = 0;
            _codec.Touch(entry);
            var copy = new CacheRow(LocalCache.Entries, id, row.Parent, null, entry.Version, entry.UpdatedAt, false, _codec.EncodeEntry(entry),
                row.Secret is null ? null : _codec.EncodeSecret(id, _codec.DecodeSecret(row.Id, row.Secret)),
                row.Otp is null ? null : _codec.EncodeOtp(id, _codec.DecodeOtp(row.Id, row.Otp)));
            _cache.WriteLocal([(copy, 0)]);
            return name;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ───────────────────────────── Benutzer & Rechte ─────────────────────────────

    /// <summary>Alle Benutzer der Datenquelle (nur Administratoren).</summary>
    public Task<IReadOnlyList<ServerUser>> GetUsersAsync(CancellationToken ct = default)
    {
        RequireAdmin();
        return RunAsync<IReadOnlyList<ServerUser>>(Mode.Read, async (conn, tx) =>
        {
            var list = new List<ServerUser>();
            var roster = _admins?.Current;
            await using var cmd = ServerBackend.Command(conn, tx,
                "SELECT login, display_name, role, must_change_password, created_at, created_by, signing_key, kem_key, vault_key FROM itdesk.users ORDER BY login");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var login = r.GetString(0);
                var role = ServerRoles.FromDb(r.GetString(2));
                var key = r.IsDBNull(6) ? null : r.GetFieldValue<byte[]>(6);
                // Bestätigt ist nur, wessen Schlüssel im Log zu dem in der Zeile passt.
                var confirmed = role == ServerRole.Admin && key is not null && roster?.KeyOf(login) is { } logged && logged.AsSpan().SequenceEqual(key);
                list.Add(new ServerUser(login, r.IsDBNull(1) ? null : r.GetString(1), role, r.GetBoolean(3), r.GetFieldValue<DateTimeOffset>(4), r.GetString(5),
                    role == ServerRole.Admin && key is not null ? SigningFingerprint.Of(key) : null, confirmed,
                    PostQuantum: !r.IsDBNull(7) && TeamCrypto.IsHybridWrap(r.GetFieldValue<byte[]>(8))));
            }
            return list;
        }, ct);
    }

    /// <summary>
    /// Legt einen Benutzer mit eigenem Datenbank-Login an. Das Startpasswort wird dem Benutzer separat mitgeteilt;
    /// bei der ersten Anmeldung muss er ein eigenes setzen.
    /// </summary>
    public async Task CreateUserAsync(string login, string? displayName, ServerRole role, string initialPassword, CancellationToken ct = default)
    {
        RequireSignedAdmin();
        login = login.Trim();
        if (!ServerProfile.IsValidLogin(login))
            throw new ArgumentException("Der Benutzername darf nur Kleinbuchstaben, Ziffern, Punkt, Bindestrich und Unterstrich enthalten und muss mit einem Buchstaben beginnen (2–63 Zeichen).");
        var material = await Task.Run(() => NewUserKeys(initialPassword), ct);
        var dbPassword = await Task.Run(() => DbCredential.Derive(initialPassword, login), ct);
        await RunAsync(Mode.Exclusive, async (conn, tx) =>
        {
            await SignableRosterAsync(conn, tx, ct);
            // Ohne Signaturschlüssel: den erzeugt der Benutzer bei seiner ersten Anmeldung selbst. Administratoren werden erst
            // danach per Fingerabdruck bestätigt.
            await InsertUserRowAsync(conn, tx, login, displayName, role, material,
                TeamCrypto.WrapVaultFor(_vault, material, login), UserKeyProof.Sign(_userKey, login, material.PublicKey, material.KemPublicKey), Login,
                _keyGeneration, mustChange: true, ct);
            await _db.CreateLoginAsync(conn, tx, login, dbPassword, role, ct);
        }, ct);
    }

    /// <summary>Rolle eines Benutzers ändern (wirkt sofort; es muss mindestens ein Administrator bleiben).</summary>
    /// <remarks>
    /// Befördern ändert nur die Rolle in der Datenbank; signieren darf der neue Administrator erst nach
    /// <see cref="ConfirmAdminAsync"/>. Herabstufen nimmt ihn aus dem Administrator-Log und erneuert seine Bestätigungen.
    /// </remarks>
    public Task SetUserRoleAsync(string login, ServerRole role, CancellationToken ct = default)
    {
        RequireSignedAdmin();
        if (role != ServerRole.Admin && string.Equals(login, Login, StringComparison.OrdinalIgnoreCase))
            throw new DataSourceException("Du kannst dich nicht selbst herabstufen. Das muss ein anderer bestätigter Administrator tun.");
        return RunAsync(Mode.Exclusive, async (conn, tx) =>
        {
            var roster = await SignableRosterAsync(conn, tx, ct);
            if (role != ServerRole.Admin) await DropAdminAsync(conn, tx, roster, login, ct);
            await _db.SetRoleAsync(conn, tx, login, role, ct);
        }, ct);
    }

    /// <summary>
    /// Bestätigt einen Administrator: Sein Signaturschlüssel kommt ins Administrator-Log, wenn der Fingerabdruck zu dem passt,
    /// den er selbst genannt hat (so fällt ein vom Datenbankbetreiber untergeschobener Schlüssel auf).
    /// </summary>
    public Task ConfirmAdminAsync(string login, string fingerprint, CancellationToken ct = default)
    {
        RequireSignedAdmin();
        return RunAsync(Mode.Exclusive, async (conn, tx) =>
        {
            var roster = await SignableRosterAsync(conn, tx, ct);
            ServerRole role;
            byte[]? key, pub, proof, kem;
            string? proofBy;
            await using (var cmd = ServerBackend.Command(conn, tx, "SELECT role, signing_key, public_key, key_proof, key_proof_by, kem_key FROM itdesk.users WHERE login = @l"))
            {
                ServerBackend.Add(cmd, "l", login, DbType.String);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) throw new DataSourceException($"Unbekannter Benutzer „{login}“.");
                role = ServerRoles.FromDb(r.GetString(0));
                key = r.IsDBNull(1) ? null : r.GetFieldValue<byte[]>(1);
                pub = r.GetFieldValue<byte[]>(2);
                proof = r.IsDBNull(3) ? null : r.GetFieldValue<byte[]>(3);
                proofBy = r.IsDBNull(4) ? null : r.GetString(4);
                kem = r.IsDBNull(5) ? null : r.GetFieldValue<byte[]>(5);
            }
            if (role != ServerRole.Admin) throw new DataSourceException($"„{login}“ hat nicht die Rolle Administrator.");
            if (roster.IsAdmin(login)) throw new DataSourceException($"„{login}“ ist schon als Administrator bestätigt.");
            if (key is null)
                throw new DataSourceException($"„{login}“ hat noch keinen Fingerabdruck. Er entsteht bei der ersten Anmeldung mit dieser IT-Desk-Version.");
            // Mit ML-KEM-Schlüssel genügt auch die bisherige Bestätigung des X25519-Schlüssels (die hybride holt die Wartung nach).
            if (!UserKeyProof.Check(roster, proofBy, proof, login, pub, kem) && !UserKeyProof.Check(roster, proofBy, proof, login, pub))
                throw new DataSourceException($"Der Schlüssel von „{login}“ ist nicht bestätigt. Setze das Passwort zurück und bestätige danach erneut.");
            if (!SigningFingerprint.Matches(fingerprint, key))
                throw new DataSourceException($"Der Fingerabdruck passt nicht zu dem, der für „{login}“ auf dem Server liegt. " +
                    "Lass ihn dir noch einmal nennen. Passt er weiterhin nicht, wurde der Schlüssel möglicherweise in der Datenbank verändert.");
            await AppendAdminAsync(conn, tx, roster, AdminAction.Add, login, key, ct);
        }, ct);
    }

    /// <summary>Anzeigename eines Benutzers ändern (Administratoren).</summary>
    public Task SetUserDisplayNameAsync(string login, string? displayName, CancellationToken ct = default)
    {
        RequireAdmin();
        return RunAsync(Mode.Write, async (conn, tx) =>
        {
            await using var cmd = ServerBackend.Command(conn, tx, $"UPDATE itdesk.users SET display_name = @n, updated_at = {_db.Now} WHERE login = @l");
            ServerBackend.Add(cmd, "n", Clean(displayName), DbType.String);
            ServerBackend.Add(cmd, "l", login, DbType.String);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    /// <summary>
    /// Passwort eines Benutzers zurücksetzen (z. B. vergessen). Sein alter privater Schlüssel ist ohne das alte Passwort
    /// nicht mehr nutzbar, daher bekommt er ein neues Schlüsselpaar und den Team-Schlüssel neu verpackt.
    /// </summary>
    public async Task ResetUserPasswordAsync(string login, string newPassword, CancellationToken ct = default)
    {
        RequireSignedAdmin();
        if (login == Login) throw new ArgumentException("Das eigene Passwort bitte über „Passwort ändern“ ändern.");
        var material = await Task.Run(() => NewUserKeys(newPassword), ct);
        var dbPassword = await Task.Run(() => DbCredential.Derive(newPassword, login), ct);
        await RunAsync(Mode.Exclusive, async (conn, tx) =>
        {
            // Ein zurückgesetzter Administrator verliert seinen Signaturschlüssel und muss neu bestätigt werden.
            var roster = await SignableRosterAsync(conn, tx, ct);
            await DropAdminAsync(conn, tx, roster, login, ct);
            await using (var cmd = ServerBackend.Command(conn, tx, $"""
                UPDATE itdesk.users SET public_key = @pub, private_key = @priv, kdf_salt = @salt, kdf_mem = @mem, kdf_passes = @passes,
                  vault_key = @vk, key_proof = @proof, key_proof_by = @by, signing_key = NULL, signing_private = NULL,
                  kem_key = @kk, kem_private = @kp, kem_attest = NULL,
                  key_generation = @g, must_change_password = @must, updated_at = {_db.Now}
                WHERE login = @l
                """))
            {
                ServerBackend.Add(cmd, "pub", material.PublicKey, DbType.Binary);
                ServerBackend.Add(cmd, "priv", material.WrappedPrivateKey, DbType.Binary);
                ServerBackend.Add(cmd, "salt", material.Salt, DbType.Binary);
                ServerBackend.Add(cmd, "mem", material.MemoryKiB, DbType.Int32);
                ServerBackend.Add(cmd, "passes", material.Passes, DbType.Int32);
                ServerBackend.Add(cmd, "kk", material.KemPublicKey, DbType.Binary);
                ServerBackend.Add(cmd, "kp", material.WrappedKemKey, DbType.Binary);
                ServerBackend.Add(cmd, "vk", TeamCrypto.WrapVaultFor(_vault, material, login), DbType.Binary);
                ServerBackend.Add(cmd, "proof", UserKeyProof.Sign(_userKey, login, material.PublicKey, material.KemPublicKey), DbType.Binary);
                ServerBackend.Add(cmd, "by", Login, DbType.String);
                ServerBackend.Add(cmd, "g", _keyGeneration, DbType.Int32);
                ServerBackend.Add(cmd, "must", true, DbType.Boolean);
                ServerBackend.Add(cmd, "l", login, DbType.String);
                if (await cmd.ExecuteNonQueryAsync(ct) == 0) throw new DataSourceException($"Unbekannter Benutzer „{login}“.");
            }
            await _db.SetPasswordAsync(conn, tx, login, dbPassword, ct);
        }, ct);
    }

    /// <summary>
    /// Entfernt einen Benutzer samt Datenbank-Login. Anschließend wird der Team-Schlüssel gewechselt und alles neu
    /// verschlüsselt, damit ein evtl. zwischengespeicherter alter Schlüssel für neue Daten wertlos ist.
    /// </summary>
    public Task RemoveUserAsync(string login, CancellationToken ct = default)
    {
        RequireSignedAdmin();
        if (login == Login) throw new ArgumentException("Das eigene Konto kann nicht entfernt werden.");
        return RotateKeyAsync(login, ct);
    }

    /// <summary>Team-Schlüssel wechseln und alle Datensätze neu verschlüsseln (z. B. nach Verdacht auf Kompromittierung).</summary>
    public Task RotateKeyAsync(CancellationToken ct = default)
    {
        RequireSignedAdmin();
        return RotateKeyAsync(null, ct);
    }

    private async Task RotateKeyAsync(string? removeLogin, CancellationToken ct)
    {
        using (var next = Vault.CreateTeam())
        {
            await RunAsync(Mode.Exclusive, async (conn, tx) =>
            {
                var generation = _keyGeneration + 1;
                var roster = await SignableRosterAsync(conn, tx, ct);
                if (removeLogin is not null)
                {
                    roster = await DropAdminAsync(conn, tx, roster, removeLogin, ct);
                    await _db.DropLoginAsync(conn, tx, removeLogin, ct);
                }

                var old = _vault;
                await ReencryptAsync(conn, tx, "SELECT id, data FROM itdesk.folders", "UPDATE itdesk.folders SET data = @p1 WHERE id = @p0",
                    r => [r.GetGuid(0), RecordCodec.Reencrypt(old, next, r.GetFieldValue<byte[]>(1), RecordCodec.FolderPurpose(r.GetGuid(0)))], ct);
                await ReencryptAsync(conn, tx, "SELECT id, data, secret, otp FROM itdesk.entries", "UPDATE itdesk.entries SET data = @p1, secret = @p2, otp = @p3 WHERE id = @p0",
                    r =>
                    {
                        var id = r.GetGuid(0);
                        return [id,
                            RecordCodec.Reencrypt(old, next, r.GetFieldValue<byte[]>(1), RecordCodec.EntryPurpose(id)),
                            r.IsDBNull(2) ? null : RecordCodec.Reencrypt(old, next, r.GetFieldValue<byte[]>(2), RecordCodec.SecretPurpose(id)),
                            r.IsDBNull(3) ? null : RecordCodec.Reencrypt(old, next, r.GetFieldValue<byte[]>(3), RecordCodec.OtpPurpose(id))];
                    }, ct);
                await ReencryptAsync(conn, tx, "SELECT id, kind, data, secret FROM itdesk.objects", "UPDATE itdesk.objects SET data = @p1, secret = @p2 WHERE id = @p0",
                    r =>
                    {
                        var id = r.GetGuid(0);
                        var kind = r.GetString(1);
                        return [id,
                            RecordCodec.Reencrypt(old, next, r.GetFieldValue<byte[]>(2), RecordCodec.ObjectPurpose(kind, id)),
                            r.IsDBNull(3) ? null : RecordCodec.Reencrypt(old, next, r.GetFieldValue<byte[]>(3), RecordCodec.ObjectSecretPurpose(kind, id))];
                    }, ct);
                await ReencryptAsync(conn, tx, "SELECT id, name FROM itdesk.groups", "UPDATE itdesk.groups SET name = @p1 WHERE id = @p0",
                    r => [r.GetGuid(0), RecordCodec.Reencrypt(old, next, r.GetFieldValue<byte[]>(1), RecordCodec.GroupPurpose(r.GetGuid(0)))], ct);
                // Neuen Schlüssel nur für bestätigte öffentliche Schlüssel verpacken: Ein in der Datenbank eingeschleuster
                // Schlüssel hat keine gültige Bestätigung eines Administrators und bekäme sonst den neuen Team-Schlüssel.
                // Hybrid für alle mit bestätigtem ML-KEM-Schlüssel; klassisch nur, solange die Kette das noch erlaubt. Sind alle
                // hybrid, wird die neue Generation mit „nur noch hybrid“ markiert (danach nie mehr klassisch).
                var previous = (await ReadChainAsync(conn, tx, ct)).Find(l => l.Generation == generation - 1) ?? throw new TeamKeyChangedException();
                var allHybrid = !Legacy && roster.AllHybrid;
                var users = await ReadUserKeysAsync(conn, tx, ct);
                var trust = users.ToDictionary(u => u.Login, u => Legacy ? KeyTrust.Classic : Trust(roster, u, old, _keyGeneration), StringComparer.Ordinal);
                await ReencryptAsync(conn, tx, "SELECT login, public_key, key_proof, key_proof_by, kem_key FROM itdesk.users",
                    "UPDATE itdesk.users SET vault_key = @p1, key_generation = @p2, key_proof = @p3, key_proof_by = @p4 WHERE login = @p0",
                    r =>
                    {
                        var login = r.GetString(0);
                        // Der entfernte Benutzer ist gerade gelöscht worden. Liefert der Server ihn trotzdem, ist die Datenbank
                        // manipuliert: Seine (echte) alte Bestätigung darf ihm nicht den neuen Schlüssel verschaffen.
                        if (removeLogin is not null && string.Equals(login, removeLogin, StringComparison.OrdinalIgnoreCase))
                            throw new DataSourceException($"Der Server liefert den entfernten Benutzer „{login}“ weiterhin aus – die Datenbank verhält sich " +
                                "nicht wie erwartet. Der Team-Schlüssel wurde nicht gewechselt.");
                        var pub = r.GetFieldValue<byte[]>(1);
                        var proof = r.IsDBNull(2) ? null : r.GetFieldValue<byte[]>(2);
                        var proofBy = r.IsDBNull(3) ? null : r.GetString(3);
                        var kem = r.IsDBNull(4) ? null : r.GetFieldValue<byte[]>(4);
                        // Bewertung aus derselben Transaktion; Abweichung zwischen den beiden Lesevorgängen gilt als ungültig.
                        var row = users.Find(u => u.Login == login);
                        var t = row is not null && row.PublicKey.AsSpan().SequenceEqual(pub) && (row.Kem ?? []).AsSpan().SequenceEqual(kem ?? [])
                            ? trust[login] : KeyTrust.Invalid;
                        switch (t)
                        {
                            case KeyTrust.Hybrid:
                                return [login, TeamCrypto.WrapVaultFor(next, pub, kem, login), generation, proof, proofBy];
                            case KeyTrust.HybridPending:
                                return [login, TeamCrypto.WrapVaultFor(next, pub, kem, login), generation, UserKeyProof.Sign(_userKey, login, pub, kem), Login];
                            case KeyTrust.Classic:
                                if (previous.PostQuantum)
                                    throw new DataSourceException($"Der Schlüssel von „{login}“ ist nur klassisch bestätigt, diese Datenquelle verlangt aber quantensichere " +
                                        "Verpackung – möglicherweise wurde er direkt in der Datenbank verändert. Setze das Passwort dieses Benutzers zurück und wechsle " +
                                        "den Team-Schlüssel danach erneut.");
                                allHybrid = false;
                                return [login, TeamCrypto.WrapVaultFor(next, pub, null, login), generation, proof, proofBy];
                            default:
                                throw new DataSourceException($"Der Schlüssel von „{login}“ ist nicht bestätigt – er wurde möglicherweise direkt in der Datenbank verändert. " +
                                    "Setze das Passwort dieses Benutzers zurück (das erzeugt einen neuen, bestätigten Schlüssel) und wechsle den Team-Schlüssel danach erneut.");
                        }
                    }, ct);

                // Schlüsselkette fortsetzen: Das Glied unterschreibt dieser Administrator mit dem neuesten Log-Stand.
                await InsertChainAsync(conn, tx, KeyChain.Create(generation, next, roster, Login, _userKey,
                    allHybrid || previous.PostQuantum ? KeyChain.PostQuantumRequired : 0), ct);

                await using var cmd = ServerBackend.Command(conn, tx,
                    $"UPDATE itdesk.vault SET key_generation = @g, check_blob = @c, updated_at = {_db.Now}, updated_by = {_db.CurrentUser} WHERE id = 1");
                ServerBackend.Add(cmd, "g", generation, DbType.Int32);
                ServerBackend.Add(cmd, "c", next.EncryptString(CheckText, CheckPurpose(generation)), DbType.Binary);
                await cmd.ExecuteNonQueryAsync(ct);
            }, ct);
        }

        // Neuen Schlüssel übernehmen (lokale Kopie wird dabei umgeschlüsselt) und den neu verschlüsselten Stand holen.
        try { await SyncLockedAsync(raise: false, ct); }
        catch (DataSourceException) when (_state == DataSourceState.Offline) { /* holt der Listener nach */ }
    }

    /// <summary>Liest alle Zeilen, berechnet die neuen Werte und schreibt sie zurück (Parameter @p0, @p1, …).</summary>
    private static async Task ReencryptAsync(DbConnection conn, DbTransaction tx, string select, string update,
        Func<DbDataReader, object?[]> map, CancellationToken ct)
    {
        var rows = new List<object?[]>();
        await using (var cmd = ServerBackend.Command(conn, tx, select))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) rows.Add(map(r));

        foreach (var values in rows)
        {
            await using var cmd = ServerBackend.Command(conn, tx, update);
            for (var i = 0; i < values.Length; i++)
                ServerBackend.Add(cmd, "p" + i, values[i], values[i] switch
                {
                    Guid => DbType.Guid,
                    string => DbType.String,
                    int => DbType.Int32,
                    _ => DbType.Binary,
                });
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>
    /// Eigenes Passwort ändern (nur online): Datenbank-Login und Schutz des privaten Schlüssels werden gemeinsam umgestellt.
    /// Wirft <see cref="WrongPasswordException"/>, wenn das bisherige Passwort falsch ist.
    /// </summary>
    public async Task ChangeOwnPasswordAsync(string currentPassword, string newPassword, CancellationToken ct = default)
    {
        if (newPassword.Length < Vault.MinPasswordLength)
            throw new ArgumentException($"Das neue Passwort muss mindestens {Vault.MinPasswordLength} Zeichen haben.");
        if (newPassword == currentPassword)
            throw new ArgumentException("Das neue Passwort muss sich vom bisherigen unterscheiden.");
        UserKeyMaterial? updated = null;
        var currentDb = await Task.Run(() => DbCredential.Derive(currentPassword, Login), ct);
        var newDb = await Task.Run(() => DbCredential.Derive(newPassword, Login), ct);
        await RunAsync(Mode.Write, async (conn, tx) =>
        {
            var row = await ReadOwnRowAsync(_db, conn, tx, ct) ?? throw new AccessRevokedException();
            try { updated = await Task.Run(() => TeamCrypto.ChangePassword(row.Material, currentPassword, newPassword), ct); }
            catch (WrongPasswordException) { throw new WrongPasswordException("Das bisherige Passwort ist falsch."); }

            await using (var cmd = ServerBackend.Command(conn, tx, $"""
                UPDATE itdesk.users SET private_key = @priv, kdf_salt = @salt, kdf_mem = @mem, kdf_passes = @passes,
                  signing_private = @sp, kem_private = @kp, must_change_password = @must, updated_at = {_db.Now}
                WHERE login = {_db.CurrentUser} AND public_key = @pub
                  AND (signing_key = @sk OR (signing_key IS NULL AND @sk IS NULL))
                  AND (kem_key = @kk OR (kem_key IS NULL AND @kk IS NULL))
                """))
            {
                ServerBackend.Add(cmd, "kp", updated.WrappedKemKey, DbType.Binary);
                ServerBackend.Add(cmd, "kk", row.Material.KemPublicKey, DbType.Binary);
                // Hat ein anderer Rechner inzwischen den Signaturschlüssel gesetzt, passt der neu verpackte Teil nicht dazu.
                ServerBackend.Add(cmd, "sp", updated.WrappedSigningKey, DbType.Binary);
                ServerBackend.Add(cmd, "pub", row.Material.PublicKey, DbType.Binary);
                ServerBackend.Add(cmd, "sk", row.Material.SigningPublicKey, DbType.Binary);
                ServerBackend.Add(cmd, "priv", updated.WrappedPrivateKey, DbType.Binary);
                ServerBackend.Add(cmd, "salt", updated.Salt, DbType.Binary);
                ServerBackend.Add(cmd, "mem", updated.MemoryKiB, DbType.Int32);
                ServerBackend.Add(cmd, "passes", updated.Passes, DbType.Int32);
                ServerBackend.Add(cmd, "must", false, DbType.Boolean);
                if (await cmd.ExecuteNonQueryAsync(ct) == 0)
                    throw new DataSourceException("Dein Konto wurde gerade auf einem anderen Rechner geändert. Melde dich neu an und versuch es noch einmal.");
            }
            await _db.SetOwnPasswordAsync(conn, tx, Login, currentDb, newDb, ct);
        }, ct);

        // Neues Passwort schützt ab jetzt auch die lokale Kopie; neue Verbindungen mit dem neuen Passwort aufbauen.
        await _gate.WaitAsync(ct);
        try
        {
            lock (_cacheLock)
            {
                _material = updated!;
                MustChangePassword = false;
                SaveKeysLocked();
            }
            await _db.ChangePasswordAsync(newDb);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ───────────────────────────── Ordnerberechtigungen ─────────────────────────────

    /// <summary>Alle eingeschränkten Ordner mit ihren Mitgliedern (nur Administratoren).</summary>
    public Task<IReadOnlyList<FolderAcl>> GetFolderAclsAsync(CancellationToken ct = default)
    {
        RequireAdmin();
        return RunAsync<IReadOnlyList<FolderAcl>>(Mode.Read, async (conn, tx) =>
        {
            var map = new Dictionary<Guid, (DateTimeOffset At, string By, List<FolderAclMember> Members)>();
            await using var cmd = ServerBackend.Command(conn, tx, """
                SELECT a.folder_id, a.updated_at, a.updated_by, m.login, m.can_edit
                FROM itdesk.acl_folders a LEFT JOIN itdesk.acl_members m ON m.folder_id = a.folder_id
                ORDER BY a.folder_id, m.login
                """);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var id = r.GetGuid(0);
                if (!map.TryGetValue(id, out var acl))
                    map[id] = acl = (r.GetFieldValue<DateTimeOffset>(1), r.GetString(2), []);
                if (!r.IsDBNull(3)) acl.Members.Add(new FolderAclMember(r.GetString(3), r.GetBoolean(4)));
            }
            await r.DisposeAsync();

            var groups = new Dictionary<Guid, List<FolderAclGroup>>();
            await using (var gcmd = ServerBackend.Command(conn, tx, "SELECT folder_id, group_id, can_edit FROM itdesk.acl_groups"))
            await using (var gr = await gcmd.ExecuteReaderAsync(ct))
                while (await gr.ReadAsync(ct))
                {
                    var fid = gr.GetGuid(0);
                    if (!groups.TryGetValue(fid, out var list)) groups[fid] = list = [];
                    list.Add(new FolderAclGroup(gr.GetGuid(1), gr.GetBoolean(2)));
                }
            return map.Select(kv => new FolderAcl(kv.Key, kv.Value.Members, kv.Value.At, kv.Value.By)
            {
                Groups = groups.TryGetValue(kv.Key, out var g) ? g : [],
            }).ToList();
        }, ct);
    }

    /// <summary>
    /// Ordner einschränken (<paramref name="members"/>; leer = nur Administratoren) oder die Einschränkung aufheben
    /// (<c>null</c>). Wirkt auf den Ordner und alles darunter; die Clients der Betroffenen gleichen danach vollständig ab.
    /// </summary>
    public Task SetFolderAclAsync(Guid folderId, IReadOnlyList<FolderAclMember>? members, CancellationToken ct = default) =>
        SetFolderAclAsync(folderId, members, null, ct);

    /// <summary>
    /// Wie oben, zusätzlich mit Gruppen (<paramref name="groups"/>; <c>null</c> oder leer = keine Gruppe). Wer in einer
    /// eingetragenen Gruppe ist, hat dieselben Rechte wie ein direkt eingetragener Benutzer; „darf ändern“ gilt, wenn es
    /// auf einem der beiden Wege gesetzt ist.
    /// </summary>
    public Task SetFolderAclAsync(Guid folderId, IReadOnlyList<FolderAclMember>? members, IReadOnlyList<FolderAclGroup>? groups,
        CancellationToken ct = default)
    {
        RequireAdmin();
        if (members is not null && members.Select(m => m.Login).Distinct().Count() != members.Count)
            throw new ArgumentException("Jeder Benutzer darf nur einmal eingetragen sein.");
        if (groups is not null && groups.Select(g => g.GroupId).Distinct().Count() != groups.Count)
            throw new ArgumentException("Jede Gruppe darf nur einmal eingetragen sein.");
        if (members is null && groups is { Count: > 0 })
            throw new ArgumentException("Gruppen lassen sich nur bei einem eingeschränkten Ordner eintragen.");
        return RunAsync(Mode.Write, async (conn, tx) =>
        {
            foreach (var table in (string[])["itdesk.acl_members", "itdesk.acl_groups"])
            {
                await using var del = ServerBackend.Command(conn, tx, $"DELETE FROM {table} WHERE folder_id = @f");
                ServerBackend.Add(del, "f", folderId, DbType.Guid);
                await del.ExecuteNonQueryAsync(ct);
            }
            if (members is null)
            {
                await using var cmd = ServerBackend.Command(conn, tx, "DELETE FROM itdesk.acl_folders WHERE folder_id = @f");
                ServerBackend.Add(cmd, "f", folderId, DbType.Guid);
                await cmd.ExecuteNonQueryAsync(ct);
                return;
            }
            await using (var upd = ServerBackend.Command(conn, tx,
                $"UPDATE itdesk.acl_folders SET updated_at = {_db.Now}, updated_by = {_db.CurrentUser} WHERE folder_id = @f"))
            {
                ServerBackend.Add(upd, "f", folderId, DbType.Guid);
                if (await upd.ExecuteNonQueryAsync(ct) == 0)
                {
                    await using var ins = ServerBackend.Command(conn, tx, "INSERT INTO itdesk.acl_folders(folder_id) VALUES (@f)");
                    ServerBackend.Add(ins, "f", folderId, DbType.Guid);
                    await ins.ExecuteNonQueryAsync(ct);
                }
            }
            foreach (var m in members)
            {
                await using var ins = ServerBackend.Command(conn, tx, "INSERT INTO itdesk.acl_members(folder_id, login, can_edit) VALUES (@f, @l, @e)");
                ServerBackend.Add(ins, "f", folderId, DbType.Guid);
                ServerBackend.Add(ins, "l", m.Login, DbType.String);
                ServerBackend.Add(ins, "e", m.CanEdit, DbType.Boolean);
                await ins.ExecuteNonQueryAsync(ct);
            }
            foreach (var g in groups ?? [])
            {
                await using var ins = ServerBackend.Command(conn, tx, "INSERT INTO itdesk.acl_groups(folder_id, group_id, can_edit) VALUES (@f, @g, @e)");
                ServerBackend.Add(ins, "f", folderId, DbType.Guid);
                ServerBackend.Add(ins, "g", g.GroupId, DbType.Guid);
                ServerBackend.Add(ins, "e", g.CanEdit, DbType.Boolean);
                await ins.ExecuteNonQueryAsync(ct);
            }
        }, ct);
    }

    // ───────────────────────────── Gruppen ─────────────────────────────

    /// <summary>Zuletzt gelesene Gruppennamen, für die Anzeige im Protokoll.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> _groupNames = new();

    /// <summary>Alle Benutzergruppen mit Mitgliedern (nur Administratoren).</summary>
    public Task<IReadOnlyList<ServerGroup>> GetGroupsAsync(CancellationToken ct = default)
    {
        RequireAdmin();
        return RunAsync<IReadOnlyList<ServerGroup>>(Mode.Read, async (conn, tx) =>
        {
            var rows = new List<(Guid Id, byte[] Name, DateTimeOffset At, string By)>();
            await using (var cmd = ServerBackend.Command(conn, tx, "SELECT id, name, updated_at, updated_by FROM itdesk.groups"))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct))
                    rows.Add((r.GetGuid(0), r.GetFieldValue<byte[]>(1), r.GetFieldValue<DateTimeOffset>(2), r.GetString(3)));

            var members = new Dictionary<Guid, List<string>>();
            await using (var cmd = ServerBackend.Command(conn, tx, "SELECT group_id, login FROM itdesk.group_members ORDER BY login"))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct))
                {
                    var gid = r.GetGuid(0);
                    if (!members.TryGetValue(gid, out var list)) members[gid] = list = [];
                    list.Add(r.GetString(1));
                }

            var result = new List<ServerGroup>(rows.Count);
            foreach (var row in rows)
            {
                string? name;
                try { name = _codec.DecodeGroupName(row.Id, row.Name); }
                catch (InvalidDataSourceException) { name = null; }
                if (name is not null) _groupNames[row.Id] = name;
                result.Add(new ServerGroup(row.Id, name, members.TryGetValue(row.Id, out var m) ? m : [], row.At, row.By));
            }
            return result.OrderBy(g => g.Name ?? "", StringComparer.CurrentCultureIgnoreCase).ToList();
        }, ct);
    }

    /// <summary>Gruppe anlegen oder ändern (Name und Mitglieder werden vollständig ersetzt).</summary>
    public Task SaveGroupAsync(Guid id, string name, IReadOnlyCollection<string> members, CancellationToken ct = default)
    {
        RequireAdmin();
        name = name.Trim();
        if (name.Length is 0 or > 100) throw new ArgumentException("Der Gruppenname muss 1 bis 100 Zeichen lang sein.");
        if (members.Distinct(StringComparer.Ordinal).Count() != members.Count)
            throw new ArgumentException("Jeder Benutzer darf nur einmal in der Gruppe sein.");
        return RunAsync(Mode.Write, async (conn, tx) =>
        {
            var blob = _codec.EncodeGroupName(id, name);
            await using (var upd = ServerBackend.Command(conn, tx,
                $"UPDATE itdesk.groups SET name = @n, updated_at = {_db.Now}, updated_by = {_db.CurrentUser} WHERE id = @g"))
            {
                ServerBackend.Add(upd, "g", id, DbType.Guid);
                ServerBackend.Add(upd, "n", blob, DbType.Binary);
                if (await upd.ExecuteNonQueryAsync(ct) == 0)
                {
                    await using var ins = ServerBackend.Command(conn, tx, "INSERT INTO itdesk.groups(id, name) VALUES (@g, @n)");
                    ServerBackend.Add(ins, "g", id, DbType.Guid);
                    ServerBackend.Add(ins, "n", blob, DbType.Binary);
                    await ins.ExecuteNonQueryAsync(ct);
                }
            }

            // Mitglieder nur abgleichen statt neu schreiben: so bleibt das Protokoll lesbar (wer kam dazu, wer ging).
            var current = new HashSet<string>(StringComparer.Ordinal);
            await using (var cmd = ServerBackend.Command(conn, tx, "SELECT login FROM itdesk.group_members WHERE group_id = @g"))
            {
                ServerBackend.Add(cmd, "g", id, DbType.Guid);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) current.Add(r.GetString(0));
            }
            foreach (var login in current.Where(l => !members.Contains(l)))
            {
                await using var del = ServerBackend.Command(conn, tx, "DELETE FROM itdesk.group_members WHERE group_id = @g AND login = @l");
                ServerBackend.Add(del, "g", id, DbType.Guid);
                ServerBackend.Add(del, "l", login, DbType.String);
                await del.ExecuteNonQueryAsync(ct);
            }
            foreach (var login in members.Where(l => !current.Contains(l)))
            {
                await using var ins = ServerBackend.Command(conn, tx, "INSERT INTO itdesk.group_members(group_id, login) VALUES (@g, @l)");
                ServerBackend.Add(ins, "g", id, DbType.Guid);
                ServerBackend.Add(ins, "l", login, DbType.String);
                await ins.ExecuteNonQueryAsync(ct);
            }
            _groupNames[id] = name;
        }, ct);
    }

    /// <summary>Gruppe löschen. Ihre Freigaben verschwinden mit; die Ordner bleiben eingeschränkt.</summary>
    public Task DeleteGroupAsync(Guid id, CancellationToken ct = default)
    {
        RequireAdmin();
        return RunAsync(Mode.Write, async (conn, tx) =>
        {
            await using var del = ServerBackend.Command(conn, tx, "DELETE FROM itdesk.groups WHERE id = @g");
            ServerBackend.Add(del, "g", id, DbType.Guid);
            await del.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    // ───────────────────────────── Protokoll ─────────────────────────────

    /// <summary>Verbindungen, die offline geöffnet wurden; sie werden beim nächsten Protokolleintrag nachgetragen.</summary>
    private readonly List<Guid> _pendingConnections = [];

    /// <summary>
    /// Trägt ins Protokoll ein, dass der angemeldete Benutzer die Sitzung geöffnet hat (Nachweis „wer war wann verbunden“).
    /// Offline wird die Verbindung vorgemerkt und beim nächsten Eintrag nachgetragen (dann mit der Zeit des Nachtragens).
    /// Fehler werden nicht weitergereicht: Das Protokoll darf das Verbinden nie verhindern.
    /// </summary>
    public async Task<bool> LogConnectionAsync(Guid entryId, CancellationToken ct = default)
    {
        lock (_pendingConnections) _pendingConnections.Add(entryId);
        if (_disposed || _state == DataSourceState.Offline) return false;
        List<Guid>? batch = null;
        try
        {
            // Der Rumpf läuft hinter _gate, also nie zweimal gleichzeitig: Jede vorgemerkte Verbindung wird genau einmal gesendet.
            await RunAsync(Mode.Write, async (conn, tx) =>
            {
                lock (_pendingConnections)
                {
                    batch = [.. _pendingConnections];
                    _pendingConnections.Clear();
                }
                foreach (var id in batch)
                {
                    await using var cmd = ServerBackend.Command(conn, tx, _db.LogConnectionSql);
                    ServerBackend.Add(cmd, "item", id, DbType.Guid);
                    await cmd.ExecuteNonQueryAsync(ct);
                }
            }, ct);
            return true;
        }
        catch (Exception)
        {
            if (batch is not null) lock (_pendingConnections) _pendingConnections.InsertRange(0, batch);
            return false;
        }
    }

    /// <summary>Änderungsprotokoll (neueste zuerst) mit Filter und Seiten (nur Administratoren).</summary>
    public Task<AuditPage> GetAuditAsync(AuditQuery query, CancellationToken ct = default)
    {
        RequireAdmin();
        return RunAsync(Mode.Read, async (conn, tx) =>
        {
            var where = new List<string>();
            void Bind(DbCommand cmd)
            {
                if (query.Login is { Length: > 0 }) ServerBackend.Add(cmd, "login", query.Login, DbType.String);
                if (query.Item is { Length: > 0 })
                {
                    ServerBackend.Add(cmd, "item", query.Item.ToLowerInvariant(), DbType.String);
                    ServerBackend.Add(cmd, "itemU", query.Item.ToUpperInvariant(), DbType.String);
                }
                if (query.From is { } from) ServerBackend.Add(cmd, "from", from.ToUniversalTime(), DbType.DateTimeOffset);
                if (query.To is { } to) ServerBackend.Add(cmd, "to", to.ToUniversalTime(), DbType.DateTimeOffset);
                for (var i = 0; i < (query.Tables?.Count ?? 0); i++) ServerBackend.Add(cmd, "t" + i, query.Tables![i], DbType.String);
            }
            if (query.Login is { Length: > 0 }) where.Add("login = @login");
            if (query.Item is { Length: > 0 }) where.Add("item IN (@item, @itemU)"); // GUIDs: PostgreSQL klein, SQL Server groß
            if (query.From is not null) where.Add("at >= @from");
            if (query.To is not null) where.Add("at < @to");
            if (query.Tables is { Count: > 0 } tables) where.Add($"tbl IN ({string.Join(", ", tables.Select((_, i) => "@t" + i))})");
            var filter = where.Count == 0 ? "" : " WHERE " + string.Join(" AND ", where);

            long total;
            await using (var count = ServerBackend.Command(conn, tx, "SELECT COUNT(*) FROM itdesk.audit" + filter))
            {
                Bind(count);
                total = Convert.ToInt64(await count.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
            }

            var list = new List<AuditRecord>();
            await using var cmd = ServerBackend.Command(conn, tx,
                "SELECT id, at, login, tbl, item, op, version FROM itdesk.audit" + filter
                + " ORDER BY id DESC OFFSET @off ROWS FETCH NEXT @lim ROWS ONLY");
            Bind(cmd);
            ServerBackend.Add(cmd, "off", Math.Max(0, query.Offset), DbType.Int32);
            ServerBackend.Add(cmd, "lim", Math.Clamp(query.Limit, 1, 1000), DbType.Int32);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(new AuditRecord(r.GetInt64(0), r.GetFieldValue<DateTimeOffset>(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.GetString(5), r.IsDBNull(6) ? null : r.GetInt64(6)));
            return new AuditPage(list, total);
        }, ct);
    }

    /// <summary>
    /// Prüft die Hash-Kette des gesamten Protokolls (nur Administratoren). <paramref name="anchor"/> ist der bei der letzten
    /// Prüfung gemerkte Stand – damit fällt auch auf, wenn jemand mit Datenbankrechten die ganze Kette neu berechnet hat.
    /// </summary>
    public Task<AuditVerification> VerifyAuditAsync(AuditAnchor? anchor, CancellationToken ct = default)
    {
        RequireAdmin();
        return RunAsync(Mode.Read, async (conn, tx) =>
        {
            var links = new List<AuditLink>();
            await using var cmd = ServerBackend.Command(conn, tx,
                "SELECT id, at, login, tbl, item, op, version, seq, hash FROM itdesk.audit ORDER BY seq");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var record = new AuditRecord(r.GetInt64(0), r.GetFieldValue<DateTimeOffset>(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.GetString(5), r.IsDBNull(6) ? null : r.GetInt64(6));
                links.Add(new AuditLink(record, r.IsDBNull(7) ? 0 : r.GetInt64(7), r.IsDBNull(8) ? [] : r.GetFieldValue<byte[]>(8)));
            }
            return AuditChain.Verify(links, _db.AuditEncoding, anchor);
        }, ct);
    }

    /// <summary>Alle Konten, die im Protokoll vorkommen (für den Filter; nur Administratoren).</summary>
    public Task<IReadOnlyList<string>> GetAuditLoginsAsync(CancellationToken ct = default)
    {
        RequireAdmin();
        return RunAsync<IReadOnlyList<string>>(Mode.Read, async (conn, tx) =>
        {
            var list = new List<string>();
            await using var cmd = ServerBackend.Command(conn, tx, "SELECT DISTINCT login FROM itdesk.audit ORDER BY login");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(r.GetString(0));
            return list;
        }, ct);
    }

    /// <summary>
    /// Lesbarer Name des betroffenen Datensatzes einer Protokollzeile – aus der lokalen Kopie entschlüsselt (der Server kennt nur IDs).
    /// Gelöschte oder unbekannte Datensätze erscheinen mit ihrer ID.
    /// </summary>
    /// <summary>Bereich der Verbindungszeilen im Protokoll.</summary>
    public const string ConnectionsTable = "connections";

    public string DescribeAuditItem(AuditRecord record)
    {
        string Folder(string id) => Guid.TryParse(id, out var g) ? Name(LocalCache.Folders, g) ?? id : id;
        string Group(string id) => Guid.TryParse(id, out var g) && _groupNames.TryGetValue(g, out var n) ? $"„{n}“" : id;
        string? Name(string table, Guid id)
        {
            lock (_cacheLock)
            {
                if (_disposed) return null;
                return NameOf(_cache.Get(table, id));
            }
        }
        switch (record.Table)
        {
            case LocalCache.Folders or LocalCache.Entries or LocalCache.Objects when Guid.TryParse(record.Item, out var id):
                return Name(record.Table, id) ?? record.Item;
            case ConnectionsTable when Guid.TryParse(record.Item, out var entryId):
                return Name(LocalCache.Entries, entryId) ?? record.Item;
            case "acl_folders":
                return Folder(record.Item);
            case "acl_members":
                var space = record.Item.IndexOf(' ');
                return space > 0 ? $"{Folder(record.Item[..space])} – {record.Item[(space + 1)..]}" : Folder(record.Item);
            case "groups":
                return Group(record.Item);
            case "group_members":
                var gs = record.Item.IndexOf(' ');
                return gs > 0 ? $"{Group(record.Item[..gs])} – {record.Item[(gs + 1)..]}" : Group(record.Item);
            case "acl_groups":
                var fs = record.Item.IndexOf(' ');
                return fs > 0 ? $"{Folder(record.Item[..fs])} – Gruppe {Group(record.Item[(fs + 1)..])}" : Folder(record.Item);
            default:
                return record.Item;
        }
    }

    // ───────────────────────────── Änderungen anderer ─────────────────────────────

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        var loginRejected = false;
        while (!ct.IsCancellationRequested && _outdated is null)
        {
            try
            {
                await using var conn = await _db.OpenAsync(ct);
                delay = TimeSpan.FromSeconds(2);
                loginRejected = false;
                await BackgroundSyncAsync(ct); // nach (Wieder-)Verbindung: Ausstehendes senden, Verpasstes holen
                if (_outdated is not null) return; // Datenbank verlangt neuere Version: nicht weiter verbinden
                await _db.WatchAsync(conn, ScheduleSync, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (_db.IsLoginRejected(ex))
            {
                SetState(DataSourceState.Offline);
                if (!loginRejected)
                {
                    loginRejected = true;
                    RaiseNotice("Der Server lehnt die Anmeldung ab – wurde dein Passwort geändert? Bitte die Datenquelle neu öffnen.");
                }
            }
            catch (Exception)
            {
                SetState(DataSourceState.Offline);
            }
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { return; }
            delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
        }
    }

    // Mehrere Änderungen kurz hintereinander (z. B. Schlüsselwechsel) nur einmal abgleichen.
    private void ScheduleSync()
    {
        if (!_disposed) _debounce.Change(400, Timeout.Infinite);
    }

    // ───────────────────────────── Hilfsfunktionen ─────────────────────────────

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Merkt sich Versions- und Änderungsfelder, um sie nach einem fehlgeschlagenen Speichern zurückzusetzen.</summary>
    private static Action Snapshot(ItemBase item)
    {
        var (v, ca, cb, ua, ub) = (item.Version, item.CreatedAt, item.CreatedBy, item.UpdatedAt, item.UpdatedBy);
        return () => (item.Version, item.CreatedAt, item.CreatedBy, item.UpdatedAt, item.UpdatedBy) = (v, ca, cb, ua, ub);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _cts.CancelAsync();
        if (_listener is not null)
        {
            try { await _listener; }
            catch { /* beim Beenden egal */ }
        }
        await _debounce.DisposeAsync();
        await _gate.WaitAsync();
        try
        {
            lock (_cacheLock)
            {
                _vault.Dispose();
                _userKey.Dispose();
                _cache.Dispose();
            }
            await _db.DisposeAsync();
        }
        finally
        {
            _gate.Release();
        }
        _cts.Dispose();
    }
}
