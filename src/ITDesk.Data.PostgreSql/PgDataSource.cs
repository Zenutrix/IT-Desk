using System.Data;
using ITDesk.Core;
using ITDesk.Crypto;
using ITDesk.Data.Common;
using Npgsql;
using NpgsqlTypes;

namespace ITDesk.Data.PostgreSql;

/// <summary>
/// Team-Datenquelle auf einem PostgreSQL-Server. Alle Inhalte werden im Client Ende-zu-Ende verschlüsselt
/// (gleiches Datensatzformat wie die <c>.itdesk</c>-Datei); der Server sieht nur IDs, Ordnerstruktur, Versionen und Zeitstempel.
/// <list type="bullet">
/// <item>Anmeldung mit eigenem Datenbank-Login; dasselbe Passwort schützt den privaten Schlüssel des Benutzers.</item>
/// <item>Rechte über Rollen (Nur lesen / Bearbeiten / Administrator) und Row-Level-Security auf dem Server.</item>
/// <item>Lokaler, verschlüsselter Cache: Lesen kommt immer aus dem Cache, Änderungen gehen zuerst dorthin und werden
///   sofort (online) bzw. nach dem Wiederverbinden (offline) zum Server übertragen.</item>
/// <item>Gleichzeitige Änderungen werden über Versionsnummern erkannt. Online: <see cref="ConflictException"/>.
///   Offline gemachte Sitzungs-Änderungen landen bei einem Konflikt als Kopie neben der Server-Fassung (<see cref="Notice"/>).</item>
/// <item>Änderungen anderer kommen per LISTEN/NOTIFY sofort an (<see cref="RemoteChanged"/>).</item>
/// <item>Beim Entfernen eines Benutzers wird der Team-Schlüssel gewechselt und alles neu verschlüsselt.</item>
/// </list>
/// </summary>
public sealed class PgDataSource : IDataSource
{
    /// <summary>Version des laufenden Programms; wird von der App beim Start gesetzt (für die Versionssperre).</summary>
    public static string? ClientVersion { get; set; }

    private const string Channel = "itdesk_changes";
    private const string CheckText = "itdesk-team-vault-check";
    private static string CheckPurpose(int generation) => $"vault-check:{generation}";

    private readonly SemaphoreSlim _gate = new(1, 1);   // Server-Vorgänge (Abgleich, Verwaltung) nacheinander
    private readonly Lock _cacheLock = new();           // Cache, Codec und Schlüsselwechsel
    private readonly LocalCache _cache;
    private readonly string _appName;
    private readonly UserPrivateKey _userKey;
    private readonly CancellationTokenSource _cts = new();
    private readonly Timer _debounce;
    private readonly List<string> _noticeBacklog = [];
    private NpgsqlDataSource _ds;
    private Vault _vault;
    private RecordCodec _codec;
    private int _keyGeneration;
    private UserKeyMaterial _material;
    private byte[] _wrappedVault;
    private byte[] _check;
    private Task? _listener;
    private DataSourceState _state;
    private int _syncQueued;
    private string? _lastXmin; // pro Instanz: eine zweite Instanz mit derselben lokalen Kopie hat ihren eigenen Stand
    private string? _lastNotice;
    private bool _disposed;

    private PgDataSource(ServerProfile profile, NpgsqlDataSource ds, string appName, LocalCache cache, UserPrivateKey userKey, Vault vault,
        CachedKeys keys, DataSourceState state)
    {
        Profile = profile;
        _ds = ds;
        _appName = appName;
        _cache = cache;
        _userKey = userKey;
        _vault = vault;
        _codec = new RecordCodec(vault, profile.Username);
        _keyGeneration = keys.KeyGeneration;
        _material = keys.Material;
        _wrappedVault = keys.VaultKey;
        _check = keys.Check;
        _state = state;
        _lastXmin = cache.LastXmin;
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
    public static async Task<PgDataSource> OpenAsync(ServerProfile profile, string password, CancellationToken ct = default)
    {
        if (!ServerProfile.IsValidLogin(profile.Username))
            throw new ArgumentException("Ungültiger Benutzername (nur Kleinbuchstaben, Ziffern, Punkt, Bindestrich, Unterstrich).");

        var appName = $"IT-Desk {ClientVersion ?? "dev"} {Guid.NewGuid():N}";
        if (appName.Length > 60) appName = appName[..60];
        var ds = profile.CreateDataSource(password, appName);
        LocalCache? cache = null;
        UserPrivateKey? userKey = null;
        Vault? vault = null;
        PgDataSource? source = null;
        try
        {
            cache = LocalCache.Open(profile);
            CachedKeys keys;
            var state = DataSourceState.Online;
            try
            {
                (userKey, vault, keys) = await ConnectAsync(ds, profile, password, cache, ct);
            }
            catch (Exception ex) when (PgErrors.IsConnectionProblem(ex) && cache.ReadKeys() is not null)
            {
                (userKey, vault, keys) = await UnlockOfflineAsync(cache, profile, password, ct);
                state = DataSourceState.Offline;
            }

            source = new PgDataSource(profile, ds, appName, cache, userKey, vault, keys, state);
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
            if (source is not null) await source.DisposeAsync();
            else
            {
                vault?.Dispose();
                userKey?.Dispose();
                cache?.Dispose();
                await ds.DisposeAsync();
            }
            throw PgErrors.Translate(ex, profile);
        }
    }

    private static async Task<(UserPrivateKey, Vault, CachedKeys)> ConnectAsync(NpgsqlDataSource ds, ServerProfile profile, string password,
        LocalCache cache, CancellationToken ct)
    {
        await using var conn = await ds.OpenConnectionAsync(ct);
        if (!await PgSchema.ScalarAsync<bool>(conn, null, "SELECT to_regclass('itdesk.schema_info') IS NOT NULL", ct))
            throw new ServerNotSetUpException($"IT-Desk ist in der Datenbank „{profile.Database}“ auf {profile.Host} noch nicht eingerichtet.");
        if (await PgSchema.ScalarAsync<bool>(conn, null, "SELECT rolsuper FROM pg_roles WHERE rolname = current_user", ct))
            throw new DataSourceException("Bitte nicht mit einem Superuser anmelden, sondern mit dem eigenen IT-Desk-Benutzer (z. B. dem bei der Einrichtung angelegten Administrator).");

        var info = await SchemaInfo.ReadAsync(conn, null, ct);
        if (info.CheckClient() is { } tooOld) throw new DataSourceException(tooOld);
        if (info.SchemaVersion < PgSchema.CurrentVersion)
            throw new DataSourceSetupException("Die Datenbank hat einen älteren Schema-Stand. Bitte „Server einrichten“ mit dem Einrichtungskonto ausführen, um sie zu aktualisieren.");

        var row = await ReadOwnRowAsync(conn, null, ct);
        if (row is null && cache.ReadKeys() is not null && !await PgSchema.ScalarAsync<bool>(conn, null, "SELECT itdesk.is_admin()", ct))
        {
            cache.Clear();
            throw new AccessRevokedException();
        }
        row ??= await BootstrapAsync(conn, profile.Username, password, ct);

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

    private static async Task<OwnRow?> ReadOwnRowAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT display_name, role, public_key, private_key, kdf_salt, kdf_mem, kdf_passes, vault_key, key_generation, must_change_password
            FROM itdesk.users WHERE login = current_user
            """, conn, tx);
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

    private static async Task<(int Generation, byte[] Check)?> ReadVaultAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT key_generation, check_blob FROM itdesk.vault WHERE id = 1", conn, tx);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (r.GetInt32(0), r.GetFieldValue<byte[]>(1)) : null;
    }

    private static void VerifyCheck(Vault vault, byte[] check, int generation)
    {
        if (vault.DecryptString(check, CheckPurpose(generation)) != CheckText)
            throw new InvalidDataSourceException("Der Team-Schlüssel passt nicht zur Datenbank.");
    }

    /// <summary>Erste Anmeldung des Administrators nach der Einrichtung: Schlüsselpaar und Team-Schlüssel erzeugen.</summary>
    private static async Task<OwnRow> BootstrapAsync(NpgsqlConnection conn, string login, string password, CancellationToken ct)
    {
        if (!await PgSchema.ScalarAsync<bool>(conn, null, "SELECT itdesk.is_admin()", ct))
            throw new DataSourceException($"Für das Konto „{login}“ ist in IT-Desk noch kein Zugang eingerichtet. Ein Administrator kann dich unter Extras → Benutzer & Rechte anlegen.");

        var material = await Task.Run(() => TeamCrypto.CreateUserKeys(password), ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await PgSchema.ExecAsync(conn, tx, $"SELECT pg_advisory_xact_lock({PgSchema.VaultLockKey})", ct);
        if (await ReadOwnRowAsync(conn, tx, ct) is { } existing) return existing; // gleichzeitig schon angelegt
        if (await ReadVaultAsync(conn, tx, ct) is not null)
            throw new DataSourceException($"Für das Konto „{login}“ fehlt der Schlüssel. Ein anderer Administrator muss dir unter Extras → Benutzer & Rechte Zugang geben.");

        using var team = Vault.CreateTeam();
        const int generation = 1;
        await using (var cmd = new NpgsqlCommand("INSERT INTO itdesk.vault(id, key_generation, check_blob) VALUES (1, @g, @c)", conn, tx))
        {
            cmd.Parameters.AddWithValue("g", generation);
            cmd.Parameters.AddWithValue("c", team.EncryptString(CheckText, CheckPurpose(generation)));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await InsertUserRowAsync(conn, tx, login, null, ServerRole.Admin, material, TeamCrypto.WrapVaultFor(team, material.PublicKey, login), generation, mustChange: false, ct);
        await tx.CommitAsync(ct);
        return (await ReadOwnRowAsync(conn, null, ct))!;
    }

    private static async Task InsertUserRowAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string login, string? displayName, ServerRole role,
        UserKeyMaterial material, byte[] wrappedVault, int generation, bool mustChange, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO itdesk.users(login, display_name, role, public_key, private_key, kdf_salt, kdf_mem, kdf_passes, vault_key, key_generation, must_change_password)
            VALUES (@l, @n, @r, @pub, @priv, @salt, @mem, @passes, @vk, @g, @must)
            """, conn, tx);
        cmd.Parameters.AddWithValue("l", login);
        cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Text) { Value = (object?)Clean(displayName) ?? DBNull.Value });
        cmd.Parameters.AddWithValue("r", role.ToDb());
        cmd.Parameters.AddWithValue("pub", material.PublicKey);
        cmd.Parameters.AddWithValue("priv", material.WrappedPrivateKey);
        cmd.Parameters.AddWithValue("salt", material.Salt);
        cmd.Parameters.AddWithValue("mem", material.MemoryKiB);
        cmd.Parameters.AddWithValue("passes", material.Passes);
        cmd.Parameters.AddWithValue("vk", wrappedVault);
        cmd.Parameters.AddWithValue("g", generation);
        cmd.Parameters.AddWithValue("must", mustChange);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ───────────────────────────── Ausführung (nur online) ─────────────────────────────

    private enum Mode { Read, Write, Exclusive }

    /// <summary>
    /// Führt einen Server-Vorgang (Benutzerverwaltung, Passwort, Schlüsselwechsel) in einer Transaktion aus. Schreiben:
    /// geteilte Sperre auf den Team-Schlüssel, damit nie mit einem gerade ersetzten Schlüssel geschrieben wird.
    /// </summary>
    private async Task<T> RunAsync<T>(Mode mode, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> body, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await _ds.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(mode == Mode.Read ? IsolationLevel.RepeatableRead : IsolationLevel.ReadCommitted, ct);
            if (mode != Mode.Read)
                await PgSchema.ExecAsync(conn, tx, $"SELECT pg_advisory_xact_lock{(mode == Mode.Exclusive ? "" : "_shared")}({PgSchema.VaultLockKey})", ct);
            await EnsureCurrentKeyAsync(conn, tx, ct);
            var result = await body(conn, tx);
            await tx.CommitAsync(ct);
            SetState(DataSourceState.Online);
            return result;
        }
        catch (Exception ex) when (PgErrors.IsConnectionProblem(ex))
        {
            SetState(DataSourceState.Offline);
            throw PgErrors.Translate(ex, Profile);
        }
        catch (Exception ex)
        {
            throw PgErrors.Translate(ex, Profile);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task RunAsync(Mode mode, Func<NpgsqlConnection, NpgsqlTransaction, Task> body, CancellationToken ct) =>
        RunAsync<bool>(mode, async (c, t) => { await body(c, t); return true; }, ct);

    /// <summary>
    /// Prüft, ob der Zugang noch besteht, übernimmt Rollenänderungen und wechselt nach einem Schlüsselwechsel auf den neuen
    /// Team-Schlüssel (der lokale Cache wird dabei mit umgeschlüsselt).
    /// </summary>
    private async Task EnsureCurrentKeyAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        int generation, userGeneration;
        byte[] check, wrapped;
        ServerRole role;
        bool mustChange;
        string? displayName;
        await using (var cmd = new NpgsqlCommand("""
            SELECT v.key_generation, v.check_blob, u.key_generation, u.vault_key, u.role, u.must_change_password, u.display_name
            FROM itdesk.vault v LEFT JOIN itdesk.users u ON u.login = current_user WHERE v.id = 1
            """, conn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) throw new DataSourceException("Der Team-Schlüssel fehlt in der Datenbank.");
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
        if (roleChanged) StateChanged?.Invoke();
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
                _lastXmin = null;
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
        catch (Exception ex) when (PgErrors.IsConnectionProblem(ex))
        {
            SetState(DataSourceState.Offline); // Änderung bleibt vorgemerkt
        }
        catch (Exception ex)
        {
            throw PgErrors.Translate(ex, Profile);
        }
        finally
        {
            _gate.Release();
            StateChanged?.Invoke();
        }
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
            // Sitzungen zuerst, dann Unterordner von innen nach außen, der Ordner selbst zuletzt.
            var (folders, entries) = _cache.Subtree(folderId);
            var parents = folders.ToDictionary(f => f.Id, f => f.Parent);
            int Depth(Guid id)
            {
                var d = 0;
                for (var p = parents.GetValueOrDefault(id); p is { } pid && pid != folderId && parents.ContainsKey(pid) && d < 1000; p = parents.GetValueOrDefault(pid)) d++;
                return id == folderId ? -1 : d;
            }
            var list = new List<(CacheRow, long)>();
            foreach (var row in entries.Concat(folders.OrderByDescending(f => Depth(f.Id))))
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
        WriteAsync(() => _cache.Get(LocalCache.Entries, entryId) is { Deleted: false } row && Tombstone(row) is { } t ? [t] : [], ct);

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
        catch (Exception ex) when (PgErrors.IsConnectionProblem(ex))
        {
            SetState(DataSourceState.Offline);
            throw PgErrors.Translate(ex, Profile);
        }
        catch (AccessRevokedException)
        {
            SetState(DataSourceState.Offline);
            RemoteChanged?.Invoke();
            throw;
        }
        catch (Exception ex)
        {
            throw PgErrors.Translate(ex, Profile);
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
        await using (var conn = await _ds.OpenConnectionAsync(ct))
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

    private async Task<(int Changes, Exception? Error, bool Copies)> PushAsync(NpgsqlConnection conn, HashSet<(string, Guid)>? interactive, CancellationToken ct)
    {
        var done = new List<PendingRow>();
        var conflicts = new List<(PendingRow P, CacheRow? Server)>();
        var rejected = new List<(PendingRow P, CacheRow? Server, PostgresException Error)>();
        await using (var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            await PgSchema.ExecAsync(conn, tx, $"SELECT pg_advisory_xact_lock_shared({PgSchema.VaultLockKey})", ct);
            await EnsureCurrentKeyAsync(conn, tx, ct); // erst danach laden: nach einem Schlüsselwechsel ist die Kopie umgeschlüsselt
            List<PendingRow> pending;
            lock (_cacheLock) pending = _cache.Pending();
            foreach (var p in pending)
            {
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
                catch (PostgresException pe) when (!PgErrors.IsConnectionProblem(pe))
                {
                    await tx.RollbackAsync("row", ct);
                    rejected.Add((p, await FetchRowAsync(conn, tx, p.Row.Table, p.Row.Id, ct), pe));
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
            foreach (var (p, server, pe) in rejected)
            {
                changes++;
                var name = NameOf(p.Row) ?? NameOf(server) ?? "Datensatz";
                _cache.ReplaceFromServer(server, p.Row.Table, p.Row.Id);
                var translated = PgErrors.Translate(pe, Profile);
                if (interactive?.Contains((p.Row.Table, p.Row.Id)) == true) error ??= translated;
                else notices.Add($"Die Änderung an „{name}“ wurde vom Server abgelehnt und verworfen: {translated.Message}");
            }
        }
        foreach (var n in notices) RaiseNotice(n);
        return (changes, error, copies);
    }

    private static async Task<bool> PushRowAsync(NpgsqlConnection conn, NpgsqlTransaction tx, PendingRow p, CancellationToken ct)
    {
        var r = p.Row;
        var insert = p.BaseVersion == 0;
        var sql = r.Table switch
        {
            LocalCache.Folders => insert
                ? "INSERT INTO itdesk.folders(id, parent_id, version, updated_at, deleted, data) VALUES (@id, @parent, @ver, @ts, @del, @data) ON CONFLICT (id) DO NOTHING"
                : "UPDATE itdesk.folders SET parent_id = @parent, version = @ver, updated_at = @ts, deleted = @del, data = @data WHERE id = @id AND version = @base",
            LocalCache.Entries => insert
                ? "INSERT INTO itdesk.entries(id, folder_id, version, updated_at, deleted, data, secret, otp) VALUES (@id, @parent, @ver, @ts, @del, @data, @secret, @otp) ON CONFLICT (id) DO NOTHING"
                : "UPDATE itdesk.entries SET folder_id = @parent, version = @ver, updated_at = @ts, deleted = @del, data = @data, secret = @secret, otp = @otp WHERE id = @id AND version = @base",
            _ => insert
                ? "INSERT INTO itdesk.objects(id, kind, version, updated_at, deleted, data, secret) VALUES (@id, @kind, @ver, @ts, @del, @data, @secret) ON CONFLICT (id) DO NOTHING"
                : "UPDATE itdesk.objects SET version = @ver, updated_at = @ts, deleted = @del, data = @data, secret = @secret WHERE id = @id AND kind = @kind AND version = @base",
        };
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("id", r.Id);
        AddUuid(cmd, "parent", r.Parent);
        cmd.Parameters.Add(new NpgsqlParameter("kind", NpgsqlDbType.Text) { Value = (object?)r.Kind ?? DBNull.Value });
        cmd.Parameters.AddWithValue("ver", r.Version);
        cmd.Parameters.AddWithValue("base", p.BaseVersion);
        cmd.Parameters.AddWithValue("ts", r.UpdatedAt.UtcDateTime);
        cmd.Parameters.AddWithValue("del", r.Deleted);
        cmd.Parameters.AddWithValue("data", r.Data);
        AddBytes(cmd, "secret", r.Secret);
        AddBytes(cmd, "otp", r.Otp);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) return false;

        if (r.Table == LocalCache.Folders && r.Deleted)
        {
            // Was andere inzwischen in den Ordner gelegt haben, mit löschen (die lokale Kopie kennt es evtl. noch nicht).
            await using var sub = new NpgsqlCommand("""
                WITH RECURSIVE sub(id) AS (
                    SELECT @id::uuid UNION SELECT f.id FROM itdesk.folders f JOIN sub ON f.parent_id = sub.id WHERE NOT f.deleted),
                e AS (
                    UPDATE itdesk.entries SET deleted = true, version = version + 1, updated_at = now(), secret = NULL, otp = NULL
                    WHERE folder_id IN (SELECT id FROM sub) AND NOT deleted RETURNING 1)
                UPDATE itdesk.folders SET deleted = true, version = version + 1, updated_at = now()
                WHERE id IN (SELECT id FROM sub) AND id <> @id AND NOT deleted
                """, conn, tx);
            sub.Parameters.AddWithValue("id", r.Id);
            await sub.ExecuteNonQueryAsync(ct);
        }
        return true;
    }

    /// <summary>Holt alles, was sich seit dem letzten Abruf geändert hat (beim ersten Mal: alles).</summary>
    private async Task<int> PullAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var rows = new List<CacheRow>();
        string xmin;
        string? since;
        await using (var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct))
        {
            // Erste Abfrage legt den Schnappschuss fest. Alles mit txid >= xmin war darin evtl. noch nicht sichtbar → nächstes Mal erneut holen.
            xmin = await PgSchema.ScalarAsync<string>(conn, tx, "SELECT pg_snapshot_xmin(pg_current_snapshot())::text", ct);
            await EnsureCurrentKeyAsync(conn, tx, ct);
            since = _lastXmin;
            foreach (var table in (string[])[LocalCache.Folders, LocalCache.Entries, LocalCache.Objects])
            {
                await using var cmd = new NpgsqlCommand(SelectSql(table) + (since is null ? " WHERE NOT deleted" : " WHERE txid >= @x::xid8"), conn, tx);
                if (since is not null) cmd.Parameters.Add(new NpgsqlParameter("x", NpgsqlDbType.Text) { Value = since });
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) rows.Add(ReadCacheRow(table, r));
            }
            await tx.CommitAsync(ct);
        }
        lock (_cacheLock)
        {
            var changed = _cache.ApplyFromServer(rows, full: since is null);
            _cache.LastXmin = _lastXmin = xmin;
            // Inkrementell zählt jede gemeldete Zeile: Eine zweite Instanz mit derselben lokalen Kopie hat sie evtl. schon eingetragen,
            // die Oberfläche dieser Instanz muss trotzdem neu laden.
            return since is null ? changed : rows.Count;
        }
    }

    private static string SelectSql(string table) => table switch
    {
        LocalCache.Folders => "SELECT id, parent_id, NULL::text, version, updated_at, deleted, data, NULL::bytea, NULL::bytea FROM itdesk.folders",
        LocalCache.Entries => "SELECT id, folder_id, NULL::text, version, updated_at, deleted, data, secret, otp FROM itdesk.entries",
        _ => "SELECT id, NULL::uuid, kind, version, updated_at, deleted, data, secret, NULL::bytea FROM itdesk.objects",
    };

    private static CacheRow ReadCacheRow(string table, NpgsqlDataReader r) => new(
        table,
        r.GetGuid(0),
        r.IsDBNull(1) ? null : r.GetGuid(1),
        r.IsDBNull(2) ? null : r.GetString(2),
        r.GetInt64(3),
        Time(r, 4),
        r.GetBoolean(5),
        r.GetFieldValue<byte[]>(6),
        r.IsDBNull(7) ? null : r.GetFieldValue<byte[]>(7),
        r.IsDBNull(8) ? null : r.GetFieldValue<byte[]>(8));

    private static async Task<CacheRow?> FetchRowAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string table, Guid id, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(SelectSql(table) + " WHERE id = @id", conn, tx);
        cmd.Parameters.AddWithValue("id", id);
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
            await using var cmd = new NpgsqlCommand(
                "SELECT login, display_name, role, must_change_password, created_at, created_by FROM itdesk.users ORDER BY login", conn, tx);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(new ServerUser(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), ServerRoles.FromDb(r.GetString(2)),
                    r.GetBoolean(3), Time(r, 4), r.GetString(5)));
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
        var verifier = Scram.CreateVerifier(initialPassword);
        await RunAsync(Mode.Write, async (conn, tx) =>
        {
            await InsertUserRowAsync(conn, tx, login, displayName, role, material,
                TeamCrypto.WrapVaultFor(_vault, material.PublicKey, login), _keyGeneration, mustChange: true, ct);
            await CallAsync(conn, tx, "SELECT itdesk.admin_create_login(@a, @b, @c)", ct, login, verifier, role.ToDb());
        }, ct);
    }

    /// <summary>Rolle eines Benutzers ändern (wirkt sofort; es muss mindestens ein Administrator bleiben).</summary>
    public Task SetUserRoleAsync(string login, ServerRole role, CancellationToken ct = default)
    {
        RequireAdmin();
        return RunAsync(Mode.Write, (conn, tx) => CallAsync(conn, tx, "SELECT itdesk.admin_set_role(@a, @b)", ct, login, role.ToDb()), ct);
    }

    /// <summary>Anzeigename eines Benutzers ändern (Administratoren; jeder für sich selbst über <see cref="ChangeOwnPasswordAsync"/> nicht nötig).</summary>
    public Task SetUserDisplayNameAsync(string login, string? displayName, CancellationToken ct = default)
    {
        RequireAdmin();
        return RunAsync(Mode.Write, async (conn, tx) =>
        {
            await using var cmd = new NpgsqlCommand("UPDATE itdesk.users SET display_name = @n, updated_at = now() WHERE login = @l", conn, tx);
            cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Text) { Value = (object?)Clean(displayName) ?? DBNull.Value });
            cmd.Parameters.AddWithValue("l", login);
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
        var verifier = Scram.CreateVerifier(newPassword);
        await RunAsync(Mode.Write, async (conn, tx) =>
        {
            await using (var cmd = new NpgsqlCommand("""
                UPDATE itdesk.users SET public_key = @pub, private_key = @priv, kdf_salt = @salt, kdf_mem = @mem, kdf_passes = @passes,
                  vault_key = @vk, key_generation = @g, must_change_password = true, updated_at = now()
                WHERE login = @l
                """, conn, tx))
            {
                cmd.Parameters.AddWithValue("pub", material.PublicKey);
                cmd.Parameters.AddWithValue("priv", material.WrappedPrivateKey);
                cmd.Parameters.AddWithValue("salt", material.Salt);
                cmd.Parameters.AddWithValue("mem", material.MemoryKiB);
                cmd.Parameters.AddWithValue("passes", material.Passes);
                cmd.Parameters.AddWithValue("vk", TeamCrypto.WrapVaultFor(_vault, material.PublicKey, login));
                cmd.Parameters.AddWithValue("g", _keyGeneration);
                cmd.Parameters.AddWithValue("l", login);
                if (await cmd.ExecuteNonQueryAsync(ct) == 0) throw new DataSourceException($"Unbekannter Benutzer „{login}“.");
            }
            await CallAsync(conn, tx, "SELECT itdesk.admin_set_password(@a, @b)", ct, login, verifier);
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
                    await CallAsync(conn, tx, "SELECT itdesk.admin_drop_login(@a)", ct, removeLogin);

                var old = _vault;
                await ReencryptAsync(conn, tx, "SELECT id, data FROM itdesk.folders", "UPDATE itdesk.folders SET data = $2 WHERE id = $1",
                    r => [r.GetGuid(0), RecordCodec.Reencrypt(old, next, r.GetFieldValue<byte[]>(1), RecordCodec.FolderPurpose(r.GetGuid(0)))], ct);
                await ReencryptAsync(conn, tx, "SELECT id, data, secret, otp FROM itdesk.entries", "UPDATE itdesk.entries SET data = $2, secret = $3, otp = $4 WHERE id = $1",
                    r =>
                    {
                        var id = r.GetGuid(0);
                        return [id,
                            RecordCodec.Reencrypt(old, next, r.GetFieldValue<byte[]>(1), RecordCodec.EntryPurpose(id)),
                            r.IsDBNull(2) ? DBNull.Value : RecordCodec.Reencrypt(old, next, r.GetFieldValue<byte[]>(2), RecordCodec.SecretPurpose(id)),
                            r.IsDBNull(3) ? DBNull.Value : RecordCodec.Reencrypt(old, next, r.GetFieldValue<byte[]>(3), RecordCodec.OtpPurpose(id))];
                    }, ct);
                await ReencryptAsync(conn, tx, "SELECT id, kind, data, secret FROM itdesk.objects", "UPDATE itdesk.objects SET data = $2, secret = $3 WHERE id = $1",
                    r =>
                    {
                        var id = r.GetGuid(0);
                        var kind = r.GetString(1);
                        return [id,
                            RecordCodec.Reencrypt(old, next, r.GetFieldValue<byte[]>(2), RecordCodec.ObjectPurpose(kind, id)),
                            r.IsDBNull(3) ? DBNull.Value : RecordCodec.Reencrypt(old, next, r.GetFieldValue<byte[]>(3), RecordCodec.ObjectSecretPurpose(kind, id))];
                    }, ct);
                await ReencryptAsync(conn, tx, "SELECT login, public_key FROM itdesk.users", "UPDATE itdesk.users SET vault_key = $2, key_generation = $3 WHERE login = $1",
                    r => [r.GetString(0), TeamCrypto.WrapVaultFor(next, r.GetFieldValue<byte[]>(1), r.GetString(0)), generation], ct);

                await using var cmd = new NpgsqlCommand(
                    "UPDATE itdesk.vault SET key_generation = @g, check_blob = @c, updated_at = now(), updated_by = session_user WHERE id = 1", conn, tx);
                cmd.Parameters.AddWithValue("g", generation);
                cmd.Parameters.AddWithValue("c", next.EncryptString(CheckText, CheckPurpose(generation)));
                await cmd.ExecuteNonQueryAsync(ct);
            }, ct);
        }

        // Neuen Schlüssel übernehmen (lokale Kopie wird dabei umgeschlüsselt) und den neu verschlüsselten Stand holen.
        try { await SyncLockedAsync(raise: false, ct); }
        catch (DataSourceException) when (_state == DataSourceState.Offline) { /* holt der Listener nach */ }
    }

    /// <summary>Liest alle Zeilen, berechnet die neuen Werte und schreibt sie gebündelt zurück.</summary>
    private static async Task ReencryptAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string select, string update,
        Func<NpgsqlDataReader, object[]> map, CancellationToken ct)
    {
        var rows = new List<object[]>();
        await using (var cmd = new NpgsqlCommand(select, conn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) rows.Add(map(r));

        foreach (var chunk in rows.Chunk(200))
        {
            await using var batch = new NpgsqlBatch(conn, tx);
            foreach (var values in chunk)
            {
                var bc = new NpgsqlBatchCommand(update);
                foreach (var v in values) bc.Parameters.Add(new NpgsqlParameter { Value = v });
                batch.BatchCommands.Add(bc);
            }
            await batch.ExecuteNonQueryAsync(ct);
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
        var verifier = Scram.CreateVerifier(newPassword);
        UserKeyMaterial? updated = null;
        await RunAsync(Mode.Write, async (conn, tx) =>
        {
            var row = await ReadOwnRowAsync(conn, tx, ct) ?? throw new AccessRevokedException();
            try { updated = await Task.Run(() => TeamCrypto.ChangePassword(row.Material, currentPassword, newPassword), ct); }
            catch (WrongPasswordException) { throw new WrongPasswordException("Das bisherige Passwort ist falsch."); }

            await using (var cmd = new NpgsqlCommand("""
                UPDATE itdesk.users SET private_key = @priv, kdf_salt = @salt, kdf_mem = @mem, kdf_passes = @passes,
                  must_change_password = false, updated_at = now()
                WHERE login = current_user
                """, conn, tx))
            {
                cmd.Parameters.AddWithValue("priv", updated.WrappedPrivateKey);
                cmd.Parameters.AddWithValue("salt", updated.Salt);
                cmd.Parameters.AddWithValue("mem", updated.MemoryKiB);
                cmd.Parameters.AddWithValue("passes", updated.Passes);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            // DDL kennt keine Parameter; der SCRAM-Hash besteht nur aus Base64-Zeichen und wird zusätzlich maskiert.
            await PgSchema.ExecAsync(conn, tx, $"ALTER ROLE CURRENT_USER PASSWORD {PgSchema.Literal(verifier)}", ct);
        }, ct);

        // Neues Passwort schützt ab jetzt auch die lokale Kopie; neue Verbindungen mit dem neuen Passwort aufbauen.
        await _gate.WaitAsync(ct);
        var old = _ds;
        try
        {
            lock (_cacheLock)
            {
                _material = updated!;
                MustChangePassword = false;
                SaveKeysLocked();
            }
            _ds = Profile.CreateDataSource(newPassword, _appName);
        }
        finally
        {
            _gate.Release();
        }
        await old.DisposeAsync();
    }

    private static async Task CallAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, CancellationToken ct, params string[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        for (var i = 0; i < args.Length; i++)
            cmd.Parameters.Add(new NpgsqlParameter(((char)('a' + i)).ToString(), NpgsqlDbType.Text) { Value = args[i] });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ───────────────────────────── Änderungen anderer (LISTEN/NOTIFY) ─────────────────────────────

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        var loginRejected = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var conn = await _ds.OpenConnectionAsync(ct);
                conn.Notification += OnNotification;
                await PgSchema.ExecAsync(conn, null, $"LISTEN {Channel}", ct);
                delay = TimeSpan.FromSeconds(2);
                loginRejected = false;
                await BackgroundSyncAsync(ct); // nach (Wieder-)Verbindung: Ausstehendes senden, Verpasstes holen
                while (!ct.IsCancellationRequested) await conn.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (PostgresException pe) when (pe.SqlState == "28P01")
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

    private void OnNotification(object sender, NpgsqlNotificationEventArgs e)
    {
        if (e.Payload != _appName) ScheduleSync(); // eigene Änderungen ignorieren
    }

    // Mehrere Änderungen kurz hintereinander (z. B. Schlüsselwechsel) nur einmal abgleichen.
    private void ScheduleSync()
    {
        if (!_disposed) _debounce.Change(400, Timeout.Infinite);
    }

    // ───────────────────────────── Hilfsfunktionen ─────────────────────────────

    private static DateTimeOffset Time(NpgsqlDataReader r, int i) =>
        new(DateTime.SpecifyKind(r.GetFieldValue<DateTime>(i), DateTimeKind.Utc));

    private static void AddUuid(NpgsqlCommand cmd, string name, Guid? value) =>
        cmd.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Uuid) { Value = value.HasValue ? value.Value : DBNull.Value });

    private static void AddBytes(NpgsqlCommand cmd, string name, byte[]? value) =>
        cmd.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Bytea) { Value = (object?)value ?? DBNull.Value });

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
            await _ds.DisposeAsync();
        }
        finally
        {
            _gate.Release();
        }
        _cts.Dispose();
    }
}
