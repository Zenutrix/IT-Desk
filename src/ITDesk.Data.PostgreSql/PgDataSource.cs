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
/// <item>Gleichzeitige Änderungen werden über Versionsnummern erkannt (<see cref="ConflictException"/>).</item>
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

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _appName;
    private readonly UserPrivateKey _userKey;
    private readonly CancellationTokenSource _cts = new();
    private readonly Timer _debounce;
    private NpgsqlDataSource _ds;
    private Vault _vault;
    private RecordCodec _codec;
    private int _keyGeneration;
    private Task? _listener;
    private DataSourceState _state = DataSourceState.Online;
    private bool _disposed;

    private PgDataSource(ServerProfile profile, NpgsqlDataSource ds, string appName, UserPrivateKey userKey, Vault vault, int generation, OwnRow row)
    {
        Profile = profile;
        _ds = ds;
        _appName = appName;
        _userKey = userKey;
        _vault = vault;
        _codec = new RecordCodec(vault, profile.Username);
        _keyGeneration = generation;
        Role = row.Role;
        UserDisplayName = row.DisplayName;
        MustChangePassword = row.MustChangePassword;
        _debounce = new Timer(_ => RemoteChanged?.Invoke(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public ServerProfile Profile { get; }
    public string DisplayName => Profile.DisplayName;
    public string Location => Profile.ToLocation();
    public string Login => Profile.Username;
    public string? UserDisplayName { get; private set; }

    /// <summary>Rolle des angemeldeten Benutzers (wird bei jeder Abfrage aktualisiert, falls ein Admin sie ändert).</summary>
    public ServerRole Role { get; private set; }
    public bool CanEdit => Role != ServerRole.ReadOnly;
    public bool IsAdmin => Role == ServerRole.Admin;

    /// <summary>Erstanmeldung mit vom Admin vergebenem Passwort: der Benutzer soll ein eigenes setzen.</summary>
    public bool MustChangePassword { get; private set; }

    public DataSourceState State => _state;
    public int PendingChanges => 0;
    public event Action? StateChanged;
    public event Action? RemoteChanged;

    // ───────────────────────────── Verbinden ─────────────────────────────

    /// <summary>
    /// Verbindet mit dem Server und entsperrt den Team-Tresor. Ist die Datenbank frisch eingerichtet und der Benutzer
    /// Administrator, wird dabei der Team-Schlüssel erzeugt. Wirft <see cref="ServerNotSetUpException"/>, wenn IT-Desk
    /// dort noch nicht eingerichtet ist, und <see cref="WrongPasswordException"/> bei falschem Passwort.
    /// </summary>
    public static async Task<PgDataSource> OpenAsync(ServerProfile profile, string password, CancellationToken ct = default)
    {
        if (!ServerProfile.IsValidLogin(profile.Username))
            throw new ArgumentException("Ungültiger Benutzername (nur Kleinbuchstaben, Ziffern, Punkt, Bindestrich, Unterstrich).");

        var appName = $"IT-Desk {ClientVersion ?? "dev"} {Guid.NewGuid():N}";
        if (appName.Length > 60) appName = appName[..60];
        var ds = profile.CreateDataSource(password, appName);
        UserPrivateKey? userKey = null;
        Vault? vault = null;
        try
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

            var row = await ReadOwnRowAsync(conn, null, ct) ?? await BootstrapAsync(conn, profile.Username, password, ct);
            userKey = await Task.Run(() => TeamCrypto.Unlock(row.Material, password), ct);

            var (generation, check) = await ReadVaultAsync(conn, null, ct)
                ?? throw new DataSourceException("Der Team-Schlüssel fehlt in der Datenbank.");
            if (row.KeyGeneration != generation)
                throw new DataSourceException("Dein Zugang verweist auf einen veralteten Team-Schlüssel. Bitte einen Administrator, dein Passwort zurückzusetzen.");
            vault = userKey.OpenVault(row.VaultKey, profile.Username);
            VerifyCheck(vault, check, generation);

            var source = new PgDataSource(profile, ds, appName, userKey, vault, generation, row);
            source._listener = Task.Run(() => source.ListenLoopAsync(source._cts.Token));
            return source;
        }
        catch (Exception ex)
        {
            vault?.Dispose();
            userKey?.Dispose();
            await ds.DisposeAsync();
            throw PgErrors.Translate(ex, profile);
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

    // ───────────────────────────── Ausführung ─────────────────────────────

    private enum Mode { Read, Write, Exclusive }

    /// <summary>
    /// Führt einen Vorgang in einer Transaktion aus. Lesen: ein konsistenter Schnappschuss. Schreiben: geteilte Sperre auf den
    /// Team-Schlüssel, damit nie mit einem gerade ersetzten Schlüssel geschrieben wird (Schlüsselwechsel nimmt sie exklusiv).
    /// </summary>
    private async Task<T> RunAsync<T>(Mode mode, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> body, CancellationToken ct, Action? onCommitted = null)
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
            onCommitted?.Invoke();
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

    private Task RunAsync(Mode mode, Func<NpgsqlConnection, NpgsqlTransaction, Task> body, CancellationToken ct, Action? onCommitted = null) =>
        RunAsync<bool>(mode, async (c, t) => { await body(c, t); return true; }, ct, onCommitted);

    /// <summary>Prüft, ob der Zugang noch besteht, übernimmt Rollenänderungen und wechselt nach einem Schlüsselwechsel auf den neuen Team-Schlüssel.</summary>
    private async Task EnsureCurrentKeyAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT v.key_generation, v.check_blob, u.key_generation, u.vault_key, u.role, u.must_change_password, u.display_name
            FROM itdesk.vault v LEFT JOIN itdesk.users u ON u.login = current_user WHERE v.id = 1
            """, conn, tx);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new DataSourceException("Der Team-Schlüssel fehlt in der Datenbank.");
        if (r.IsDBNull(2)) throw new DataSourceException("Dein Zugang zu dieser Datenquelle wurde entfernt.");

        var role = ServerRoles.FromDb(r.GetString(4));
        var changed = role != Role;
        Role = role;
        MustChangePassword = r.GetBoolean(5);
        UserDisplayName = r.IsDBNull(6) ? null : r.GetString(6);

        var generation = r.GetInt32(0);
        if (generation != _keyGeneration)
        {
            if (r.GetInt32(2) != generation)
                throw new DataSourceException("Der Team-Schlüssel wurde gewechselt, dein Zugang aber nicht erneuert. Bitte einen Administrator, dein Passwort zurückzusetzen.");
            var vault = _userKey.OpenVault(r.GetFieldValue<byte[]>(3), Login);
            try { VerifyCheck(vault, r.GetFieldValue<byte[]>(1), generation); }
            catch { vault.Dispose(); throw; }
            SwapVault(vault, generation);
        }
        if (changed) StateChanged?.Invoke();
    }

    private void SwapVault(Vault vault, int generation)
    {
        var old = _vault;
        _vault = vault;
        _codec = new RecordCodec(vault, Login);
        _keyGeneration = generation;
        old.Dispose();
    }

    private void SetState(DataSourceState state)
    {
        if (_state == state) return;
        _state = state;
        StateChanged?.Invoke();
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

    // ───────────────────────────── Ordner ─────────────────────────────

    public Task<IReadOnlyList<Folder>> GetFoldersAsync(CancellationToken ct = default) =>
        RunAsync<IReadOnlyList<Folder>>(Mode.Read, async (conn, tx) =>
        {
            var list = new List<Folder>();
            await using var cmd = new NpgsqlCommand("SELECT id, parent_id, version, updated_at, data FROM itdesk.folders WHERE NOT deleted", conn, tx);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(_codec.DecodeFolder(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetInt64(2), Time(r, 3), r.GetFieldValue<byte[]>(4)));
            return list;
        }, ct);

    public async Task SaveFolderAsync(Folder folder, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folder.Name)) throw new ArgumentException("Der Ordner braucht einen Namen.");
        if (folder.ParentId == folder.Id) throw new ArgumentException("Ein Ordner kann nicht in sich selbst liegen.");
        RequireEdit();
        var restore = Snapshot(folder);
        try
        {
            await RunAsync(Mode.Write, async (conn, tx) =>
            {
                var prev = folder.Version;
                _codec.Touch(folder);
                var data = _codec.EncodeFolder(folder);
                await using var cmd = new NpgsqlCommand(prev == 0
                    ? "INSERT INTO itdesk.folders(id, parent_id, version, updated_at, data) VALUES (@id, @parent, @ver, @ts, @data) ON CONFLICT (id) DO NOTHING"
                    : "UPDATE itdesk.folders SET parent_id = @parent, version = @ver, updated_at = @ts, data = @data, deleted = false WHERE id = @id AND version = @prev",
                    conn, tx);
                cmd.Parameters.AddWithValue("id", folder.Id);
                AddUuid(cmd, "parent", folder.ParentId);
                cmd.Parameters.AddWithValue("ver", folder.Version);
                cmd.Parameters.AddWithValue("prev", prev);
                cmd.Parameters.AddWithValue("ts", folder.UpdatedAt.UtcDateTime);
                cmd.Parameters.AddWithValue("data", data);
                if (await cmd.ExecuteNonQueryAsync(ct) == 0) throw Conflict(folder.Name);
            }, ct);
        }
        catch
        {
            restore();
            throw;
        }
    }

    public Task DeleteFolderAsync(Guid folderId, CancellationToken ct = default)
    {
        RequireEdit();
        return RunAsync(Mode.Write, async (conn, tx) =>
        {
            // Rekursiv Unterordner samt Sitzungen als gelöscht markieren (Tombstones für den späteren Offline-Abgleich).
            await using var cmd = new NpgsqlCommand("""
                WITH RECURSIVE sub(id) AS (
                    SELECT @id::uuid UNION SELECT f.id FROM itdesk.folders f JOIN sub ON f.parent_id = sub.id WHERE NOT f.deleted),
                e AS (
                    UPDATE itdesk.entries SET deleted = true, version = version + 1, updated_at = now(), secret = NULL, otp = NULL
                    WHERE folder_id IN (SELECT id FROM sub) AND NOT deleted RETURNING 1)
                UPDATE itdesk.folders SET deleted = true, version = version + 1, updated_at = now()
                WHERE id IN (SELECT id FROM sub) AND NOT deleted
                """, conn, tx);
            cmd.Parameters.AddWithValue("id", folderId);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    // ───────────────────────────── Sitzungen ─────────────────────────────

    public Task<IReadOnlyList<Entry>> GetEntriesAsync(CancellationToken ct = default) =>
        RunAsync<IReadOnlyList<Entry>>(Mode.Read, async (conn, tx) =>
        {
            var list = new List<Entry>();
            await using var cmd = new NpgsqlCommand(
                "SELECT id, folder_id, version, updated_at, data, secret IS NOT NULL, otp IS NOT NULL FROM itdesk.entries WHERE NOT deleted", conn, tx);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(_codec.DecodeEntry(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetInt64(2), Time(r, 3),
                    r.GetFieldValue<byte[]>(4), r.GetBoolean(5), r.GetBoolean(6)));
            return list;
        }, ct);

    public async Task SaveEntryAsync(Entry entry, PasswordChange password, PasswordChange otp = default, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(entry.Name)) throw new ArgumentException("Die Sitzung braucht einen Namen.");
        if (entry.JumpHostId == entry.Id) throw new ArgumentException("Eine Sitzung kann nicht ihr eigener Jump-Host sein.");
        RequireEdit();
        var restore = Snapshot(entry);
        try
        {
            await RunAsync(Mode.Write, async (conn, tx) =>
            {
                var prev = entry.Version;
                _codec.Touch(entry);
                var data = _codec.EncodeEntry(entry);
                var secretSql = password.Kind switch { PasswordChangeKind.Set => ", secret = @secret", PasswordChangeKind.Clear => ", secret = NULL", _ => "" };
                var otpSql = otp.Kind switch { PasswordChangeKind.Set => ", otp = @otp", PasswordChangeKind.Clear => ", otp = NULL", _ => "" };
                await using var cmd = new NpgsqlCommand(prev == 0
                    ? "INSERT INTO itdesk.entries(id, folder_id, version, updated_at, data, secret, otp) VALUES (@id, @folder, @ver, @ts, @data, @secret, @otp) ON CONFLICT (id) DO NOTHING"
                    : $"UPDATE itdesk.entries SET folder_id = @folder, version = @ver, updated_at = @ts, data = @data, deleted = false{secretSql}{otpSql} WHERE id = @id AND version = @prev",
                    conn, tx);
                cmd.Parameters.AddWithValue("id", entry.Id);
                AddUuid(cmd, "folder", entry.FolderId);
                cmd.Parameters.AddWithValue("ver", entry.Version);
                cmd.Parameters.AddWithValue("prev", prev);
                cmd.Parameters.AddWithValue("ts", entry.UpdatedAt.UtcDateTime);
                cmd.Parameters.AddWithValue("data", data);
                AddBytes(cmd, "secret", password.Kind == PasswordChangeKind.Set ? _codec.EncodeSecret(entry.Id, password.Value) : null);
                AddBytes(cmd, "otp", otp.Kind == PasswordChangeKind.Set ? _codec.EncodeOtp(entry.Id, otp.Value) : null);
                if (await cmd.ExecuteNonQueryAsync(ct) == 0) throw Conflict(entry.Name);
            }, ct);
        }
        catch
        {
            restore();
            throw;
        }
        RecordCodec.ApplySecretFlags(entry, password, otp);
    }

    public Task DeleteEntryAsync(Guid entryId, CancellationToken ct = default)
    {
        RequireEdit();
        return RunAsync(Mode.Write, async (conn, tx) =>
        {
            await using var cmd = new NpgsqlCommand(
                "UPDATE itdesk.entries SET deleted = true, version = version + 1, updated_at = now(), secret = NULL, otp = NULL WHERE id = @id AND NOT deleted", conn, tx);
            cmd.Parameters.AddWithValue("id", entryId);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    public Task<string?> GetPasswordAsync(Guid entryId, CancellationToken ct = default) =>
        RunAsync(Mode.Read, async (conn, tx) =>
        {
            var blob = await ReadBlobAsync(conn, tx, "SELECT secret FROM itdesk.entries WHERE id = @id AND NOT deleted", entryId, null, ct);
            return blob is null ? null : _codec.DecodeSecret(entryId, blob);
        }, ct);

    public Task<string?> GetOtpAsync(Guid entryId, CancellationToken ct = default) =>
        RunAsync(Mode.Read, async (conn, tx) =>
        {
            var blob = await ReadBlobAsync(conn, tx, "SELECT otp FROM itdesk.entries WHERE id = @id AND NOT deleted", entryId, null, ct);
            return blob is null ? null : _codec.DecodeOtp(entryId, blob);
        }, ct);

    // ───────────────────────────── Bibliothek ─────────────────────────────

    public Task<IReadOnlyList<SshKey>> GetSshKeysAsync(CancellationToken ct = default) =>
        RunAsync<IReadOnlyList<SshKey>>(Mode.Read, async (conn, tx) =>
            (await ReadObjectsAsync(conn, tx, RecordCodec.KindSshKey, ct))
                .Select(o => _codec.DecodeSshKey(o.Id, o.Version, o.Updated, o.Data, o.HasSecret)).ToList(), ct);

    public async Task SaveSshKeyAsync(SshKey key, SshKeySecret? secret, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key.Name)) throw new ArgumentException("Der Schlüssel braucht einen Namen.");
        if (secret is null && key.Version == 0) throw new ArgumentException("Für einen neuen Schlüssel fehlt der private Schlüssel.");
        RequireEdit();
        var restore = Snapshot(key);
        var hadPassphrase = key.HasPassphrase;
        try
        {
            await RunAsync(Mode.Write, async (conn, tx) =>
            {
                if (secret is not null) key.HasPassphrase = !string.IsNullOrEmpty(secret.Passphrase);
                var prev = key.Version;
                _codec.Touch(key);
                var secretBlob = secret is null ? null : _codec.EncodeSshKeySecret(key.Id, secret);
                await WriteObjectAsync(conn, tx, RecordCodec.KindSshKey, key, prev, _codec.EncodeSshKey(key), secretBlob, secret is not null, ct);
            }, ct);
        }
        catch
        {
            restore();
            key.HasPassphrase = hadPassphrase;
            throw;
        }
    }

    public Task DeleteSshKeyAsync(Guid keyId, CancellationToken ct = default)
    {
        RequireEdit();
        return RunAsync(Mode.Write, (conn, tx) => DeleteObjectAsync(conn, tx, RecordCodec.KindSshKey, keyId, ct), ct);
    }

    public Task<SshKeySecret?> GetSshKeySecretAsync(Guid keyId, CancellationToken ct = default) =>
        RunAsync(Mode.Read, async (conn, tx) =>
        {
            var blob = await ReadBlobAsync(conn, tx, "SELECT secret FROM itdesk.objects WHERE id = @id AND kind = @kind AND NOT deleted", keyId, RecordCodec.KindSshKey, ct);
            return blob is null ? null : _codec.DecodeSshKeySecret(keyId, blob);
        }, ct);

    public Task<IReadOnlyList<HighlightSet>> GetHighlightSetsAsync(CancellationToken ct = default) =>
        RunAsync<IReadOnlyList<HighlightSet>>(Mode.Read, async (conn, tx) =>
            (await ReadObjectsAsync(conn, tx, RecordCodec.KindHighlight, ct))
                .Select(o => _codec.DecodeHighlightSet(o.Id, o.Version, o.Updated, o.Data)).ToList(), ct);

    public async Task SaveHighlightSetAsync(HighlightSet set, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(set.Name)) throw new ArgumentException("Das Regelset braucht einen Namen.");
        if (set.IsPersonal) throw new ArgumentException("Persönliche Regelsets werden lokal gespeichert, nicht in der Datenquelle.");
        RequireEdit();
        var restore = Snapshot(set);
        try
        {
            await RunAsync(Mode.Write, async (conn, tx) =>
            {
                if (set.IsDefault)
                {
                    // Nur ein Standard: bei den anderen Sets das Kennzeichen entfernen.
                    var others = (await ReadObjectsAsync(conn, tx, RecordCodec.KindHighlight, ct))
                        .Select(o => _codec.DecodeHighlightSet(o.Id, o.Version, o.Updated, o.Data))
                        .Where(s => s.IsDefault && s.Id != set.Id).ToList();
                    foreach (var other in others)
                    {
                        var otherPrev = other.Version;
                        other.IsDefault = false;
                        _codec.Touch(other);
                        await WriteObjectAsync(conn, tx, RecordCodec.KindHighlight, other, otherPrev, _codec.EncodeHighlightSet(other), null, false, ct);
                    }
                }
                var prev = set.Version;
                _codec.Touch(set);
                await WriteObjectAsync(conn, tx, RecordCodec.KindHighlight, set, prev, _codec.EncodeHighlightSet(set), null, false, ct);
            }, ct);
        }
        catch
        {
            restore();
            throw;
        }
    }

    public Task DeleteHighlightSetAsync(Guid setId, CancellationToken ct = default)
    {
        RequireEdit();
        return RunAsync(Mode.Write, (conn, tx) => DeleteObjectAsync(conn, tx, RecordCodec.KindHighlight, setId, ct), ct);
    }

    private static async Task<List<(Guid Id, long Version, DateTimeOffset Updated, byte[] Data, bool HasSecret)>> ReadObjectsAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string kind, CancellationToken ct)
    {
        var list = new List<(Guid, long, DateTimeOffset, byte[], bool)>();
        await using var cmd = new NpgsqlCommand("SELECT id, version, updated_at, data, secret IS NOT NULL FROM itdesk.objects WHERE kind = @kind AND NOT deleted", conn, tx);
        cmd.Parameters.AddWithValue("kind", kind);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add((r.GetGuid(0), r.GetInt64(1), Time(r, 2), r.GetFieldValue<byte[]>(3), r.GetBoolean(4)));
        return list;
    }

    private static async Task WriteObjectAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string kind, ItemBase item, long prev,
        byte[] data, byte[]? secret, bool updateSecret, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(prev == 0
            ? "INSERT INTO itdesk.objects(id, kind, version, updated_at, data, secret) VALUES (@id, @kind, @ver, @ts, @data, @secret) ON CONFLICT (id) DO NOTHING"
            : $"UPDATE itdesk.objects SET version = @ver, updated_at = @ts, data = @data, deleted = false{(updateSecret ? ", secret = @secret" : "")} WHERE id = @id AND kind = @kind AND version = @prev",
            conn, tx);
        cmd.Parameters.AddWithValue("id", item.Id);
        cmd.Parameters.AddWithValue("kind", kind);
        cmd.Parameters.AddWithValue("ver", item.Version);
        cmd.Parameters.AddWithValue("prev", prev);
        cmd.Parameters.AddWithValue("ts", item.UpdatedAt.UtcDateTime);
        cmd.Parameters.AddWithValue("data", data);
        AddBytes(cmd, "secret", secret);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) throw Conflict(item.Name);
    }

    private static async Task DeleteObjectAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string kind, Guid id, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "UPDATE itdesk.objects SET deleted = true, version = version + 1, updated_at = now(), secret = NULL WHERE id = @id AND kind = @kind AND NOT deleted", conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("kind", kind);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<byte[]?> ReadBlobAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, Guid id, string? kind, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        if (kind is not null) cmd.Parameters.AddWithValue("kind", kind);
        return await cmd.ExecuteScalarAsync(ct) as byte[];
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
        var next = Vault.CreateTeam();
        var generation = 0;
        try
        {
            await RunAsync(Mode.Exclusive, async (conn, tx) =>
            {
                generation = _keyGeneration + 1;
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
            }, ct, onCommitted: () => SwapVault(next, generation));
        }
        catch
        {
            if (!ReferenceEquals(_vault, next)) next.Dispose();
            throw;
        }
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
    /// Eigenes Passwort ändern: Datenbank-Login und Schutz des privaten Schlüssels werden gemeinsam umgestellt.
    /// Wirft <see cref="WrongPasswordException"/>, wenn das bisherige Passwort falsch ist.
    /// </summary>
    public async Task ChangeOwnPasswordAsync(string currentPassword, string newPassword, CancellationToken ct = default)
    {
        if (newPassword.Length < Vault.MinPasswordLength)
            throw new ArgumentException($"Das neue Passwort muss mindestens {Vault.MinPasswordLength} Zeichen haben.");
        if (newPassword == currentPassword)
            throw new ArgumentException("Das neue Passwort muss sich vom bisherigen unterscheiden.");
        var verifier = Scram.CreateVerifier(newPassword);
        await RunAsync(Mode.Write, async (conn, tx) =>
        {
            var row = await ReadOwnRowAsync(conn, tx, ct) ?? throw new DataSourceException("Dein Zugang zu dieser Datenquelle wurde entfernt.");
            UserKeyMaterial updated;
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
        MustChangePassword = false;

        // Neue Verbindungen mit dem neuen Passwort aufbauen.
        await _gate.WaitAsync(ct);
        var old = _ds;
        try { _ds = Profile.CreateDataSource(newPassword, _appName); }
        finally { _gate.Release(); }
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
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var conn = await _ds.OpenConnectionAsync(ct);
                conn.Notification += OnNotification;
                await PgSchema.ExecAsync(conn, null, $"LISTEN {Channel}", ct);
                if (_state != DataSourceState.Online)
                {
                    SetState(DataSourceState.Online);
                    ScheduleRemoteChanged(); // nach Unterbrechung alles neu laden
                }
                delay = TimeSpan.FromSeconds(2);
                while (!ct.IsCancellationRequested) await conn.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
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
        if (e.Payload != _appName) ScheduleRemoteChanged(); // eigene Änderungen ignorieren
    }

    // Mehrere Änderungen kurz hintereinander (z. B. Schlüsselwechsel) nur einmal melden.
    private void ScheduleRemoteChanged()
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
            _vault.Dispose();
            _userKey.Dispose();
            await _ds.DisposeAsync();
        }
        finally
        {
            _gate.Release();
        }
        _cts.Dispose();
    }
}
