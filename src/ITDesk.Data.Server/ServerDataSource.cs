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
public sealed class ServerDataSource : IDataSource
{
    /// <summary>Version des laufenden Programms; wird von der App beim Start gesetzt (für die Versionssperre).</summary>
    public static string? ClientVersion { get; set; }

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
    private DataSourceState _state;
    private int _syncQueued;
    private string? _lastMarker; // pro Instanz: eine zweite Instanz mit derselben lokalen Kopie hat ihren eigenen Stand
    private HashSet<Guid> _readOnlyFolders;  // Ordnerberechtigung „nur lesen“ (Aufrufer hält _cacheLock)
    private bool _forceFull;                 // Sichtbarkeit hat sich geändert (z. B. Rolle) → nächster Abruf vollständig
    private string? _lastNotice;
    private bool _disposed;

    private ServerDataSource(ServerBackend db, LocalCache cache, UserPrivateKey userKey, Vault vault, CachedKeys keys, DataSourceState state)
    {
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
    public bool CanEdit => Role != ServerRole.ReadOnly;
    public bool IsAdmin => Role == ServerRole.Admin;

    /// <summary>Erstanmeldung mit vom Admin vergebenem Passwort: der Benutzer soll ein eigenes setzen.</summary>
    public bool MustChangePassword { get; private set; }

    public DataSourceState State => _state;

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
    public static async Task<ServerDataSource> OpenAsync(ServerProfile profile, string password, CancellationToken ct = default)
    {
        if (!ServerProfile.IsValidLogin(profile.Username))
            throw new ArgumentException("Ungültiger Benutzername (nur Kleinbuchstaben, Ziffern, Punkt, Bindestrich, Unterstrich).");

        var appName = $"IT-Desk {ClientVersion ?? "dev"} {Guid.NewGuid():N}";
        if (appName.Length > 60) appName = appName[..60];
        var db = ServerProviders.For(profile.Kind).CreateBackend(profile, password, appName);
        LocalCache? cache = null;
        UserPrivateKey? userKey = null;
        Vault? vault = null;
        ServerDataSource? source = null;
        try
        {
            cache = LocalCache.Open(profile);
            CachedKeys keys;
            var state = DataSourceState.Online;
            try
            {
                (userKey, vault, keys) = await ConnectAsync(db, password, cache, ct);
            }
            catch (Exception ex) when (db.IsConnectionProblem(ex) && cache.ReadKeys() is not null)
            {
                (userKey, vault, keys) = await UnlockOfflineAsync(cache, profile, password, ct);
                state = DataSourceState.Offline;
            }

            source = new ServerDataSource(db, cache, userKey, vault, keys, state);
            if (state == DataSourceState.Online)
            {
                try { await source.SyncLockedAsync(raise: false, ct); }
                catch (DataSourceException) when (source.State == DataSourceState.Offline) { /* Verbindung gerade weg: mit lokaler Kopie weiter */ }
            }
            source._listener = Task.Run(() => source.ListenLoopAsync(source._cts.Token));
            return source;
        }
        catch (Exception ex)
        {
            var translated = db.Translate(ex);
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

    private static async Task<(UserPrivateKey, Vault, CachedKeys)> ConnectAsync(ServerBackend db, string password, LocalCache cache, CancellationToken ct)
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
            throw new DataSourceSetupException("Die Datenbank hat einen älteren Schema-Stand. Bitte „Server einrichten“ mit dem Einrichtungskonto ausführen, um sie zu aktualisieren.");

        var row = await ReadOwnRowAsync(db, conn, null, ct);
        if (row is null && cache.ReadKeys() is not null && !await ServerBackend.ScalarAsync<bool>(conn, null, db.IsAdminSql, ct))
        {
            cache.Clear();
            throw new AccessRevokedException();
        }
        row ??= await BootstrapAsync(db, conn, profile.Username, password, ct);

        var (generation, check) = await ReadVaultAsync(conn, null, ct)
            ?? throw new DataSourceException("Der Team-Schlüssel fehlt in der Datenbank.");
        if (row.KeyGeneration != generation)
            throw new DataSourceException("Dein Zugang verweist auf einen veralteten Team-Schlüssel. Bitte einen Administrator, dein Passwort zurückzusetzen.");

        var userKey = await Task.Run(() => TeamCrypto.Unlock(row.Material, password), ct);
        try
        {
            var vault = userKey.OpenVault(row.VaultKey, profile.Username);
            try
            {
                VerifyCheck(vault, check, generation);
                var keys = new CachedKeys(row.DisplayName, row.Role, row.Material, row.VaultKey, generation, check, row.MustChangePassword);
                await Task.Run(() => ReconcileCache(cache, keys, password, vault, profile.Username), ct);
                cache.WriteKeys(keys);
                return (userKey, vault, keys);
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

    private static async Task<(UserPrivateKey, Vault, CachedKeys)> UnlockOfflineAsync(LocalCache cache, ServerProfile profile, string password, CancellationToken ct)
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
                return (userKey, vault, keys);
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
            SELECT display_name, role, public_key, private_key, kdf_salt, kdf_mem, kdf_passes, vault_key, key_generation, must_change_password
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

    /// <summary>Erste Anmeldung des Administrators nach der Einrichtung: Schlüsselpaar und Team-Schlüssel erzeugen.</summary>
    private static async Task<OwnRow> BootstrapAsync(ServerBackend db, DbConnection conn, string login, string password, CancellationToken ct)
    {
        if (!await ServerBackend.ScalarAsync<bool>(conn, null, db.IsAdminSql, ct))
            throw new DataSourceException($"Für das Konto „{login}“ ist in IT-Desk noch kein Zugang eingerichtet. Ein Administrator kann dich unter Extras → Benutzer & Rechte anlegen.");

        var material = await Task.Run(() => TeamCrypto.CreateUserKeys(password), ct);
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
        await InsertUserRowAsync(conn, tx, login, null, ServerRole.Admin, material, TeamCrypto.WrapVaultFor(team, material.PublicKey, login), generation, mustChange: false, ct);
        await tx.CommitAsync(ct);
        return (await ReadOwnRowAsync(db, conn, null, ct))!;
    }

    private static async Task InsertUserRowAsync(DbConnection conn, DbTransaction tx, string login, string? displayName, ServerRole role,
        UserKeyMaterial material, byte[] wrappedVault, int generation, bool mustChange, CancellationToken ct)
    {
        await using var cmd = ServerBackend.Command(conn, tx, """
            INSERT INTO itdesk.users(login, display_name, role, public_key, private_key, kdf_salt, kdf_mem, kdf_passes, vault_key, key_generation, must_change_password)
            VALUES (@l, @n, @r, @pub, @priv, @salt, @mem, @passes, @vk, @g, @must)
            """);
        ServerBackend.Add(cmd, "l", login, DbType.String);
        ServerBackend.Add(cmd, "n", Clean(displayName), DbType.String);
        ServerBackend.Add(cmd, "r", role.ToDb(), DbType.String);
        ServerBackend.Add(cmd, "pub", material.PublicKey, DbType.Binary);
        ServerBackend.Add(cmd, "priv", material.WrappedPrivateKey, DbType.Binary);
        ServerBackend.Add(cmd, "salt", material.Salt, DbType.Binary);
        ServerBackend.Add(cmd, "mem", material.MemoryKiB, DbType.Int32);
        ServerBackend.Add(cmd, "passes", material.Passes, DbType.Int32);
        ServerBackend.Add(cmd, "vk", wrappedVault, DbType.Binary);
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
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await _db.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(mode == Mode.Read ? _db.SnapshotIsolation : IsolationLevel.ReadCommitted, ct);
            if (mode != Mode.Read) await _db.LockVaultAsync(conn, tx, mode == Mode.Exclusive, ct);
            await EnsureCurrentKeyAsync(conn, tx, ct);
            var result = await body(conn, tx);
            await tx.CommitAsync(ct);
            SetState(DataSourceState.Online);
            return result;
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

        var roleChanged = role != Role;
        var changed = roleChanged || mustChange != MustChangePassword || displayName != UserDisplayName;
        Role = role;
        MustChangePassword = mustChange;
        UserDisplayName = displayName;

        if (generation != _keyGeneration)
        {
            if (userGeneration != generation)
                throw new DataSourceException("Der Team-Schlüssel wurde gewechselt, dein Zugang aber nicht erneuert. Bitte einen Administrator, dein Passwort zurückzusetzen.");
            var vault = _userKey.OpenVault(wrapped, Login);
            try { VerifyCheck(vault, check, generation); }
            catch
            {
                vault.Dispose();
                throw;
            }
            SwapVault(vault, generation, wrapped, check);
        }
        else if (changed)
        {
            lock (_cacheLock) SaveKeysLocked();
        }
        if (roleChanged)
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

    private void RequireEdit()
    {
        if (Role == ServerRole.ReadOnly) throw new DataSourceException("Du hast für diese Datenquelle nur Leserechte.");
    }

    private void RequireAdmin()
    {
        if (Role != ServerRole.Admin) throw new DataSourceException("Nur Administratoren dürfen Benutzer verwalten.");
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
            .Select(r => _codec.DecodeSshKey(r.Id, r.Version, r.UpdatedAt, r.Data, r.Secret is not null)).ToList(), ct);

    public Task<SshKeySecret?> GetSshKeySecretAsync(Guid keyId, CancellationToken ct = default) =>
        ReadAsync(() => _cache.Get(LocalCache.Objects, keyId) is { Deleted: false, Kind: RecordCodec.KindSshKey, Secret: { } s }
            ? _codec.DecodeSshKeySecret(keyId, s) : null, ct);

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
            foreach (var row in folders.OrderBy(f => Depth(f.Id)).Concat(entries))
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
                return [(new CacheRow(LocalCache.Entries, entry.Id, entry.FolderId, null, entry.Version, entry.UpdatedAt, false,
                    _codec.EncodeEntry(entry), secret, otpBlob), prev)];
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
            return Tombstone(row) is { } t ? [t] : [];
        }, ct);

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
                return [(new CacheRow(LocalCache.Objects, key.Id, null, RecordCodec.KindSshKey, key.Version, key.UpdatedAt, false,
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

    /// <summary>Jetzt abgleichen: ausstehende Änderungen senden, Neues holen. Wirft bei Verbindungsproblemen eine <see cref="DataSourceException"/>.</summary>
    public Task SyncNowAsync(CancellationToken ct = default) => SyncLockedAsync(raise: true, ct);

    private async Task<int> SyncLockedAsync(bool raise, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int changes;
        await _gate.WaitAsync(ct);
        try
        {
            if (_disposed) return 0;
            Interlocked.Exchange(ref _syncQueued, 0);
            changes = await SyncCoreAsync(null, ct);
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
        if (_disposed || Interlocked.Exchange(ref _syncQueued, 1) == 1) return;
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
            for (var pass = 0; pass < 3; pass++)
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
                else notices.Add($"Die Änderung an „{name}“ wurde vom Server abgelehnt und verworfen: {translated.Message}");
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
            _ => "UPDATE itdesk.objects SET version = @ver, updated_at = @ts, deleted = @del, data = @data, secret = @secret WHERE id = @id AND kind = @kind AND version = @base",
        };
        await using var cmd = ServerBackend.Command(conn, tx, sql);
        ServerBackend.Add(cmd, "id", r.Id, DbType.Guid);
        if (r.Table != LocalCache.Objects) ServerBackend.Add(cmd, "parent", r.Parent, DbType.Guid);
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
            await tx.CommitAsync(ct);
        }
        lock (_cacheLock)
        {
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
            await using var cmd = ServerBackend.Command(conn, tx,
                "SELECT login, display_name, role, must_change_password, created_at, created_by FROM itdesk.users ORDER BY login");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(new ServerUser(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), ServerRoles.FromDb(r.GetString(2)),
                    r.GetBoolean(3), r.GetFieldValue<DateTimeOffset>(4), r.GetString(5)));
            return list;
        }, ct);
    }

    /// <summary>
    /// Legt einen Benutzer mit eigenem Datenbank-Login an. Das Startpasswort wird dem Benutzer separat mitgeteilt;
    /// bei der ersten Anmeldung muss er ein eigenes setzen.
    /// </summary>
    public async Task CreateUserAsync(string login, string? displayName, ServerRole role, string initialPassword, CancellationToken ct = default)
    {
        RequireAdmin();
        login = login.Trim();
        if (!ServerProfile.IsValidLogin(login))
            throw new ArgumentException("Der Benutzername darf nur Kleinbuchstaben, Ziffern, Punkt, Bindestrich und Unterstrich enthalten und muss mit einem Buchstaben beginnen (2–63 Zeichen).");
        var material = await Task.Run(() => TeamCrypto.CreateUserKeys(initialPassword), ct);
        await RunAsync(Mode.Write, async (conn, tx) =>
        {
            await InsertUserRowAsync(conn, tx, login, displayName, role, material,
                TeamCrypto.WrapVaultFor(_vault, material.PublicKey, login), _keyGeneration, mustChange: true, ct);
            await _db.CreateLoginAsync(conn, tx, login, initialPassword, role, ct);
        }, ct);
    }

    /// <summary>Rolle eines Benutzers ändern (wirkt sofort; es muss mindestens ein Administrator bleiben).</summary>
    public Task SetUserRoleAsync(string login, ServerRole role, CancellationToken ct = default)
    {
        RequireAdmin();
        return RunAsync(Mode.Write, (conn, tx) => _db.SetRoleAsync(conn, tx, login, role, ct), ct);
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
        RequireAdmin();
        if (login == Login) throw new ArgumentException("Das eigene Passwort bitte über „Passwort ändern“ ändern.");
        var material = await Task.Run(() => TeamCrypto.CreateUserKeys(newPassword), ct);
        await RunAsync(Mode.Write, async (conn, tx) =>
        {
            await using (var cmd = ServerBackend.Command(conn, tx, $"""
                UPDATE itdesk.users SET public_key = @pub, private_key = @priv, kdf_salt = @salt, kdf_mem = @mem, kdf_passes = @passes,
                  vault_key = @vk, key_generation = @g, must_change_password = @must, updated_at = {_db.Now}
                WHERE login = @l
                """))
            {
                ServerBackend.Add(cmd, "pub", material.PublicKey, DbType.Binary);
                ServerBackend.Add(cmd, "priv", material.WrappedPrivateKey, DbType.Binary);
                ServerBackend.Add(cmd, "salt", material.Salt, DbType.Binary);
                ServerBackend.Add(cmd, "mem", material.MemoryKiB, DbType.Int32);
                ServerBackend.Add(cmd, "passes", material.Passes, DbType.Int32);
                ServerBackend.Add(cmd, "vk", TeamCrypto.WrapVaultFor(_vault, material.PublicKey, login), DbType.Binary);
                ServerBackend.Add(cmd, "g", _keyGeneration, DbType.Int32);
                ServerBackend.Add(cmd, "must", true, DbType.Boolean);
                ServerBackend.Add(cmd, "l", login, DbType.String);
                if (await cmd.ExecuteNonQueryAsync(ct) == 0) throw new DataSourceException($"Unbekannter Benutzer „{login}“.");
            }
            await _db.SetPasswordAsync(conn, tx, login, newPassword, ct);
        }, ct);
    }

    /// <summary>
    /// Entfernt einen Benutzer samt Datenbank-Login. Anschließend wird der Team-Schlüssel gewechselt und alles neu
    /// verschlüsselt, damit ein evtl. zwischengespeicherter alter Schlüssel für neue Daten wertlos ist.
    /// </summary>
    public Task RemoveUserAsync(string login, CancellationToken ct = default)
    {
        RequireAdmin();
        if (login == Login) throw new ArgumentException("Das eigene Konto kann nicht entfernt werden.");
        return RotateKeyAsync(login, ct);
    }

    /// <summary>Team-Schlüssel wechseln und alle Datensätze neu verschlüsseln (z. B. nach Verdacht auf Kompromittierung).</summary>
    public Task RotateKeyAsync(CancellationToken ct = default)
    {
        RequireAdmin();
        return RotateKeyAsync(null, ct);
    }

    private async Task RotateKeyAsync(string? removeLogin, CancellationToken ct)
    {
        using (var next = Vault.CreateTeam())
        {
            await RunAsync(Mode.Exclusive, async (conn, tx) =>
            {
                var generation = _keyGeneration + 1;
                if (removeLogin is not null)
                    await _db.DropLoginAsync(conn, tx, removeLogin, ct);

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
                await ReencryptAsync(conn, tx, "SELECT login, public_key FROM itdesk.users", "UPDATE itdesk.users SET vault_key = @p1, key_generation = @p2 WHERE login = @p0",
                    r => [r.GetString(0), TeamCrypto.WrapVaultFor(next, r.GetFieldValue<byte[]>(1), r.GetString(0)), generation], ct);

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
        await RunAsync(Mode.Write, async (conn, tx) =>
        {
            var row = await ReadOwnRowAsync(_db, conn, tx, ct) ?? throw new AccessRevokedException();
            try { updated = await Task.Run(() => TeamCrypto.ChangePassword(row.Material, currentPassword, newPassword), ct); }
            catch (WrongPasswordException) { throw new WrongPasswordException("Das bisherige Passwort ist falsch."); }

            await using (var cmd = ServerBackend.Command(conn, tx, $"""
                UPDATE itdesk.users SET private_key = @priv, kdf_salt = @salt, kdf_mem = @mem, kdf_passes = @passes,
                  must_change_password = @must, updated_at = {_db.Now}
                WHERE login = {_db.CurrentUser}
                """))
            {
                ServerBackend.Add(cmd, "priv", updated.WrappedPrivateKey, DbType.Binary);
                ServerBackend.Add(cmd, "salt", updated.Salt, DbType.Binary);
                ServerBackend.Add(cmd, "mem", updated.MemoryKiB, DbType.Int32);
                ServerBackend.Add(cmd, "passes", updated.Passes, DbType.Int32);
                ServerBackend.Add(cmd, "must", false, DbType.Boolean);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await _db.SetOwnPasswordAsync(conn, tx, Login, currentPassword, newPassword, ct);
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
            await _db.ChangePasswordAsync(newPassword);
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
            return map.Select(kv => new FolderAcl(kv.Key, kv.Value.Members, kv.Value.At, kv.Value.By)).ToList();
        }, ct);
    }

    /// <summary>
    /// Ordner einschränken (<paramref name="members"/>; leer = nur Administratoren) oder die Einschränkung aufheben
    /// (<c>null</c>). Wirkt auf den Ordner und alles darunter; die Clients der Betroffenen gleichen danach vollständig ab.
    /// </summary>
    public Task SetFolderAclAsync(Guid folderId, IReadOnlyList<FolderAclMember>? members, CancellationToken ct = default)
    {
        RequireAdmin();
        if (members is not null && members.Select(m => m.Login).Distinct().Count() != members.Count)
            throw new ArgumentException("Jeder Benutzer darf nur einmal eingetragen sein.");
        return RunAsync(Mode.Write, async (conn, tx) =>
        {
            await using (var del = ServerBackend.Command(conn, tx, "DELETE FROM itdesk.acl_members WHERE folder_id = @f"))
            {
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
        }, ct);
    }

    // ───────────────────────────── Protokoll ─────────────────────────────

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
                if (query.Item is { Length: > 0 }) ServerBackend.Add(cmd, "item", query.Item, DbType.String);
                if (query.From is { } from) ServerBackend.Add(cmd, "from", from.ToUniversalTime(), DbType.DateTimeOffset);
                if (query.To is { } to) ServerBackend.Add(cmd, "to", to.ToUniversalTime(), DbType.DateTimeOffset);
                for (var i = 0; i < (query.Tables?.Count ?? 0); i++) ServerBackend.Add(cmd, "t" + i, query.Tables![i], DbType.String);
            }
            if (query.Login is { Length: > 0 }) where.Add("login = @login");
            if (query.Item is { Length: > 0 }) where.Add("item = @item");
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
    public string DescribeAuditItem(AuditRecord record)
    {
        string Folder(string id) => Guid.TryParse(id, out var g) ? Name(LocalCache.Folders, g) ?? id : id;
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
            case "acl_folders":
                return Folder(record.Item);
            case "acl_members":
                var space = record.Item.IndexOf(' ');
                return space > 0 ? $"{Folder(record.Item[..space])} – {record.Item[(space + 1)..]}" : Folder(record.Item);
            default:
                return record.Item;
        }
    }

    // ───────────────────────────── Änderungen anderer ─────────────────────────────

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        var loginRejected = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var conn = await _db.OpenAsync(ct);
                delay = TimeSpan.FromSeconds(2);
                loginRejected = false;
                await BackgroundSyncAsync(ct); // nach (Wieder-)Verbindung: Ausstehendes senden, Verpasstes holen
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
