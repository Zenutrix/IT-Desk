using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ITDesk.Crypto;
using Microsoft.Data.Sqlite;

namespace ITDesk.Data.Server;

/// <summary>Eine Zeile wie auf dem Server (Inhalte verschlüsselt mit dem Team-Schlüssel).</summary>
internal sealed record CacheRow(string Table, Guid Id, Guid? Parent, string? Kind, long Version, DateTimeOffset UpdatedAt,
    bool Deleted, byte[] Data, byte[]? Secret, byte[]? Otp);

/// <summary>Lokal geänderte Zeile, die noch an den Server muss; <see cref="BaseVersion"/> = zuletzt bekannte Server-Version.</summary>
internal sealed record PendingRow(CacheRow Row, long BaseVersion);

/// <summary>Eigenes Schlüsselmaterial für die Anmeldung ohne Server.</summary>
internal sealed record CachedKeys(string? DisplayName, ServerRole Role, ITDesk.Crypto.UserKeyMaterial Material, byte[] VaultKey,
    int KeyGeneration, byte[] Check, bool MustChangePassword);

/// <summary>
/// Lokaler Cache einer Server-Datenquelle (SQLite im Benutzerprofil). Er enthält dieselben verschlüsselten Zeilen wie der
/// Server – ohne Passwort ist er so wertlos wie ein Datenbank-Backup. Dazu kommt die Ausgangswarteschlange (<c>outbox</c>)
/// für Änderungen, die noch nicht beim Server sind. Nicht threadsicher – der Aufrufer serialisiert die Zugriffe.
/// </summary>
internal sealed class LocalCache : IDisposable
{
    public const string Folders = "folders";
    public const string Entries = "entries";
    public const string Objects = "objects";
    private const int FormatVersion = 1;

    private readonly SqliteConnection _db;

    private LocalCache(string path, SqliteConnection db)
    {
        Path = path;
        _db = db;
    }

    public string Path { get; }

    /// <summary>Speicherort pro Server, Datenbank und Benutzer (Dateiname ist ein Hash, verrät also nichts).</summary>
    public static string PathFor(ServerProfile p)
    {
        var key = $"{p.Host.ToLowerInvariant()}:{p.Port}/{p.Database}/{p.Username}";
        if (p.Kind != ServerKind.PostgreSql) key = p.Kind + ":" + key; // PostgreSQL ohne Präfix (bestehende Kopien bleiben gültig)
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..20].ToLowerInvariant();
        var dir = Environment.GetEnvironmentVariable("ITDESK_CACHE_DIR")
            ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IT-Desk", "cache");
        return System.IO.Path.Combine(dir, hash + ".cache");
    }

    public static LocalCache Open(ServerProfile profile)
    {
        var path = PathFor(profile);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            db.Open();
            Exec(db, "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA secure_delete = ON;");
            Exec(db, """
                CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value BLOB);
                CREATE TABLE IF NOT EXISTS rows(
                    tbl TEXT NOT NULL, id TEXT NOT NULL, parent TEXT, kind TEXT, version INTEGER NOT NULL,
                    updated_at TEXT NOT NULL, deleted INTEGER NOT NULL, data BLOB NOT NULL, secret BLOB, otp BLOB,
                    PRIMARY KEY (tbl, id));
                CREATE TABLE IF NOT EXISTS outbox(
                    seq INTEGER PRIMARY KEY AUTOINCREMENT, tbl TEXT NOT NULL, id TEXT NOT NULL, base_version INTEGER NOT NULL,
                    UNIQUE (tbl, id));
                """);
            var cache = new LocalCache(path, db);
            if (cache.GetText("format") is null) cache.SetText("format", FormatVersion.ToString(CultureInfo.InvariantCulture));
            return cache;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    // ───────────── Meta ─────────────

    /// <summary>Abgleich-Marke des letzten Abrufs (PostgreSQL: Snapshot-xmin, SQL Server: kleinste aktive rowversion).</summary>
    public string? SyncMarker
    {
        get => GetText("last_xmin");
        set => SetText("last_xmin", value);
    }

    /// <summary>Ordner, die der Benutzer wegen einer Ordnerberechtigung nur lesen darf (Stand des letzten Abrufs).</summary>
    public HashSet<Guid> ReadOnlyFolders
    {
        get => GetText("acl_readonly") is { Length: > 0 } t ? t.Split(',').Select(Guid.Parse).ToHashSet() : [];
        set => SetText("acl_readonly", string.Join(',', value));
    }

    /// <summary>
    /// Mit dem Team-Schlüssel versiegelter Stand „zuletzt online“ und erlaubtes Höchstalter der Offline-Kopie (siehe
    /// <c>ServerDataSource.OfflinePolicy</c>). Versiegelt, damit ein Verstellen in der Datei auffällt.
    /// </summary>
    public byte[]? OfflineSeal
    {
        get => GetMeta("offline_seal");
        set => SetMeta("offline_seal", value);
    }

    /// <summary>Zuletzt gemeldetes Problem des Backup-Dienstes („ID:fail“ bzw. „ID:overdue“) – jedes nur einmal melden.</summary>
    public string? BackupServiceSeen
    {
        get => GetText("backup_service_seen");
        set => SetText("backup_service_seen", value);
    }

    /// <summary>Höchste Protokoll-ID einer Sicherung, auf die dieser Administrator schon hingewiesen wurde.</summary>
    public long? BackupSeen
    {
        get => GetText("backup_seen") is { } t ? long.Parse(t, CultureInfo.InvariantCulture) : null;
        set => SetText("backup_seen", value?.ToString(CultureInfo.InvariantCulture));
    }

    public CachedKeys? ReadKeys()
    {
        var pub = GetMeta("public_key");
        if (pub is null) return null;
        return new CachedKeys(
            GetText("display_name"),
            ServerRoles.FromDb(GetText("role")),
            new ITDesk.Crypto.UserKeyMaterial
            {
                PublicKey = pub,
                WrappedPrivateKey = GetMeta("private_key")!,
                Salt = GetMeta("kdf_salt")!,
                MemoryKiB = int.Parse(GetText("kdf_mem")!, CultureInfo.InvariantCulture),
                Passes = int.Parse(GetText("kdf_passes")!, CultureInfo.InvariantCulture),
                SigningPublicKey = GetMeta("signing_key"),
                WrappedSigningKey = GetMeta("signing_private"),
                KemPublicKey = GetMeta("kem_key"),
                WrappedKemKey = GetMeta("kem_private"),
            },
            GetMeta("vault_key")!,
            int.Parse(GetText("key_generation")!, CultureInfo.InvariantCulture),
            GetMeta("vault_check")!,
            GetText("must_change") == "1");
    }

    public void WriteKeys(CachedKeys k)
    {
        using var tx = _db.BeginTransaction();
        SetText("display_name", k.DisplayName, tx);
        SetText("role", k.Role.ToDb(), tx);
        SetMeta("public_key", k.Material.PublicKey, tx);
        SetMeta("private_key", k.Material.WrappedPrivateKey, tx);
        SetMeta("kdf_salt", k.Material.Salt, tx);
        SetText("kdf_mem", k.Material.MemoryKiB.ToString(CultureInfo.InvariantCulture), tx);
        SetText("kdf_passes", k.Material.Passes.ToString(CultureInfo.InvariantCulture), tx);
        SetMeta("signing_key", k.Material.SigningPublicKey, tx);
        SetMeta("signing_private", k.Material.WrappedSigningKey, tx);
        SetMeta("kem_key", k.Material.KemPublicKey, tx);
        SetMeta("kem_private", k.Material.WrappedKemKey, tx);
        SetMeta("vault_key", k.VaultKey, tx);
        SetText("key_generation", k.KeyGeneration.ToString(CultureInfo.InvariantCulture), tx);
        SetMeta("vault_check", k.Check, tx);
        SetText("must_change", k.MustChangePassword ? "1" : "0", tx);
        tx.Commit();
    }

    /// <summary>
    /// Zuletzt geprüftes Glied der Schlüsselkette (Generation und Hash). Neue Team-Schlüssel werden nur über eine lückenlose
    /// Kette ab diesem Glied akzeptiert. <c>null</c>: noch nie geprüft (erste Anmeldung oder ältere Datenbank).
    /// </summary>
    public (int Generation, byte[] Hash)? ChainHead
    {
        get => GetText("chain_gen") is { } g && GetMeta("chain_hash") is { } h ? (int.Parse(g, CultureInfo.InvariantCulture), h) : null;
        set
        {
            using var tx = _db.BeginTransaction();
            SetText("chain_gen", value?.Generation.ToString(CultureInfo.InvariantCulture), tx);
            SetMeta("chain_hash", value?.Hash, tx);
            tx.Commit();
        }
    }

    /// <summary>
    /// Zuletzt geprüfter Stand des Administrator-Logs (Nummer und Hash des letzten Eintrags). Spätere Logs müssen ihn
    /// unverändert enthalten, neue Kettenglieder mindestens auf ihm stehen. <c>null</c>: noch nie geprüft.
    /// </summary>
    public (int Seq, byte[] Hash)? AdminHead
    {
        get => GetText("admin_seq") is { } s && GetMeta("admin_hash") is { } h ? (int.Parse(s, CultureInfo.InvariantCulture), h) : null;
        set
        {
            using var tx = _db.BeginTransaction();
            SetText("admin_seq", value?.Seq.ToString(CultureInfo.InvariantCulture), tx);
            SetMeta("admin_hash", value?.Hash, tx);
            tx.Commit();
        }
    }

    /// <summary>
    /// Das Konto hat sich auf diesem Rechner schon mit dem abgeleiteten Login-Passwort angemeldet. Danach geht das eigentliche
    /// Passwort nie mehr an den Datenbankserver – auch nicht, wenn er die Anmeldung ablehnt. Bleibt bei <see cref="Clear"/> erhalten.
    /// </summary>
    public bool LoginMigrated
    {
        get => GetText("login_derived") == "1";
        set => SetText("login_derived", value ? "1" : null);
    }

    /// <summary>Vertrauen in Schlüsselkette und Administratoren verwerfen (nur auf ausdrücklichen Wunsch, z. B. Datenbank neu eingerichtet).</summary>
    public void ForgetChain()
    {
        Exec(_db, "DELETE FROM meta WHERE key IN ('chain_gen', 'chain_pub', 'chain_hash', 'admin_seq', 'admin_hash')");
    }

    // ───────────── Zeilen ─────────────

    public List<CacheRow> ReadAll(string table, string? kind = null)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT tbl, id, parent, kind, version, updated_at, deleted, data, secret, otp FROM rows WHERE tbl = $t AND deleted = 0"
            + (kind is null ? "" : " AND kind = $k");
        cmd.Parameters.AddWithValue("$t", table);
        if (kind is not null) cmd.Parameters.AddWithValue("$k", kind);
        return ReadRows(cmd);
    }

    public CacheRow? Get(string table, Guid id) => Get(table, id, null);

    private CacheRow? Get(string table, Guid id, SqliteTransaction? tx)
    {
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT tbl, id, parent, kind, version, updated_at, deleted, data, secret, otp FROM rows WHERE tbl = $t AND id = $id";
        cmd.Parameters.AddWithValue("$t", table);
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return ReadRows(cmd).FirstOrDefault();
    }

    /// <summary>Unterordner (rekursiv) und deren Sitzungen eines Ordners, die noch nicht gelöscht sind.</summary>
    public (List<CacheRow> Folders, List<CacheRow> Entries) Subtree(Guid folderId)
    {
        var all = ReadAll(Folders);
        var ids = new HashSet<Guid> { folderId };
        bool added;
        do
        {
            added = false;
            foreach (var f in all)
                if (f.Parent is { } p && ids.Contains(p) && ids.Add(f.Id)) added = true;
        } while (added);
        var folders = all.Where(f => ids.Contains(f.Id)).ToList();
        var entries = ReadAll(Entries).Where(e => e.Parent is { } p && ids.Contains(p)).ToList();
        return (folders, entries);
    }

    /// <summary>
    /// Server-Stand übernehmen (beim Abruf). Zeilen mit offener lokaler Änderung bleiben unangetastet.
    /// <paramref name="full"/>: vollständiger Abruf – alles andere (ohne offene Änderung) verwerfen.
    /// Gibt die Zahl der tatsächlich geänderten Zeilen zurück.
    /// </summary>
    public int ApplyFromServer(IEnumerable<CacheRow> rows, bool full = false)
    {
        using var tx = _db.BeginTransaction();
        var changed = 0;
        if (full)
            changed += Exec(_db, "DELETE FROM rows WHERE NOT EXISTS (SELECT 1 FROM outbox o WHERE o.tbl = rows.tbl AND o.id = rows.id)", tx);
        foreach (var row in rows)
        {
            if (IsPending(row.Table, row.Id, tx)) continue;
            if (!full && Get(row.Table, row.Id, tx) is { } current && current.Version == row.Version && current.Deleted == row.Deleted
                && current.Data.AsSpan().SequenceEqual(row.Data)) continue;
            Upsert(row, tx);
            changed++;
        }
        tx.Commit();
        return changed;
    }

    /// <summary>Server-Version, auf der eine offene Änderung beruht (null = keine offene Änderung).</summary>
    public long? BaseVersion(string table, Guid id)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT base_version FROM outbox WHERE tbl = $t AND id = $id";
        cmd.Parameters.AddWithValue("$t", table);
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return cmd.ExecuteScalar() is long v ? v : null;
    }

    /// <summary>Zwischengespeicherte Zeilen verwerfen (z. B. Datenbank neu angelegt); offene Änderungen nur mit <paramref name="pending"/>.</summary>
    public void Reset(bool pending)
    {
        using var tx = _db.BeginTransaction();
        if (pending) Exec(_db, "DELETE FROM outbox", tx);
        Exec(_db, "DELETE FROM rows WHERE NOT EXISTS (SELECT 1 FROM outbox o WHERE o.tbl = rows.tbl AND o.id = rows.id)", tx);
        Exec(_db, "DELETE FROM meta WHERE key = 'last_xmin'", tx);
        tx.Commit();
    }

    /// <summary>Alles löschen inkl. Schlüsselmaterial (Zugang entzogen).</summary>
    public void Clear()
    {
        using var tx = _db.BeginTransaction();
        // Gemerkte Kette und Administratoren bleiben: Sonst könnte ein vorgetäuschter Entzug das Vertrauen zurücksetzen.
        Exec(_db, "DELETE FROM outbox; DELETE FROM rows; DELETE FROM meta WHERE key NOT IN ('chain_gen', 'chain_hash', 'admin_seq', 'admin_hash', 'login_derived');", tx);
        tx.Commit();
        Exec(_db, "VACUUM");
    }

    /// <summary>Server-Stand übernehmen und eine evtl. offene lokale Änderung verwerfen (Konflikt: Server gewinnt).</summary>
    public void ReplaceFromServer(CacheRow? serverRow, string table, Guid id)
    {
        using var tx = _db.BeginTransaction();
        RemovePending(table, id, tx);
        if (serverRow is not null) Upsert(serverRow, tx);
        else Exec(_db, "DELETE FROM rows WHERE tbl = $t AND id = $id", tx, ("$t", table), ("$id", id.ToString()));
        tx.Commit();
    }

    /// <summary>Lokale Änderungen speichern und vormerken. Für bereits vorgemerkte Zeilen bleibt die ursprüngliche Basis-Version.</summary>
    public void WriteLocal(IEnumerable<(CacheRow Row, long BaseVersion)> rows)
    {
        using var tx = _db.BeginTransaction();
        foreach (var (row, baseVersion) in rows)
        {
            Upsert(row, tx);
            Exec(_db, "INSERT OR IGNORE INTO outbox(tbl, id, base_version) VALUES ($t, $id, $b)", tx,
                ("$t", row.Table), ("$id", row.Id.ToString()), ("$b", baseVersion));
        }
        tx.Commit();
    }

    public List<PendingRow> Pending()
    {
        var list = new List<PendingRow>();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            SELECT r.tbl, r.id, r.parent, r.kind, r.version, r.updated_at, r.deleted, r.data, r.secret, r.otp, o.base_version
            FROM outbox o JOIN rows r ON r.tbl = o.tbl AND r.id = o.id ORDER BY o.seq
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new PendingRow(ReadRow(r), r.GetInt64(10)));
        return list;
    }

    public int PendingCount
    {
        get
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM outbox";
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Zeile wurde in Version <paramref name="version"/> zum Server übertragen. Wurde sie inzwischen lokal weiter geändert,
    /// bleibt sie vorgemerkt – nun auf Basis der übertragenen Version.
    /// </summary>
    public void Pushed(string table, Guid id, long version)
    {
        using var tx = _db.BeginTransaction();
        if (Get(table, id, tx)?.Version == version) RemovePending(table, id, tx);
        else Exec(_db, "UPDATE outbox SET base_version = $b WHERE tbl = $t AND id = $id", tx, ("$b", version), ("$t", table), ("$id", id.ToString()));
        tx.Commit();
    }

    public void RemovePending(string table, Guid id) => RemovePending(table, id, null);

    private void RemovePending(string table, Guid id, SqliteTransaction? tx) =>
        Exec(_db, "DELETE FROM outbox WHERE tbl = $t AND id = $id", tx, ("$t", table), ("$id", id.ToString()));

    public bool IsPending(string table, Guid id) => IsPending(table, id, null);

    private bool IsPending(string table, Guid id, SqliteTransaction? tx)
    {
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM outbox WHERE tbl = $t AND id = $id";
        cmd.Parameters.AddWithValue("$t", table);
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>Nach einem Schlüsselwechsel alle Zeilen (auch vorgemerkte) auf den neuen Team-Schlüssel umschlüsseln.</summary>
    public void Reencrypt(Vault from, Vault to)
    {
        var rows = new List<CacheRow>();
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT tbl, id, parent, kind, version, updated_at, deleted, data, secret, otp FROM rows";
            rows = ReadRows(cmd);
        }
        using var tx = _db.BeginTransaction();
        foreach (var row in rows)
        {
            var (dataPurpose, secretPurpose, otpPurpose) = Purposes(row);
            Upsert(row with
            {
                Data = Common.RecordCodec.Reencrypt(from, to, row.Data, dataPurpose),
                Secret = row.Secret is null ? null : Common.RecordCodec.Reencrypt(from, to, row.Secret, secretPurpose),
                Otp = row.Otp is null ? null : Common.RecordCodec.Reencrypt(from, to, row.Otp, otpPurpose!),
            }, tx);
        }
        tx.Commit();
    }

    internal static (string Data, string Secret, string? Otp) Purposes(CacheRow row) => row.Table switch
    {
        Folders => (Common.RecordCodec.FolderPurpose(row.Id), "", null),
        Entries => (Common.RecordCodec.EntryPurpose(row.Id), Common.RecordCodec.SecretPurpose(row.Id), Common.RecordCodec.OtpPurpose(row.Id)),
        _ => (Common.RecordCodec.ObjectPurpose(row.Kind!, row.Id), Common.RecordCodec.ObjectSecretPurpose(row.Kind!, row.Id), null),
    };

    /// <summary>Cache löschen (z. B. wenn der Zugang entzogen wurde).</summary>
    public static void Delete(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var p in new[] { path, path + "-wal", path + "-shm" })
            try { File.Delete(p); } catch (IOException) { /* best effort */ }
    }

    public void Dispose() => _db.Dispose();

    // ───────────── Hilfsfunktionen ─────────────

    private void Upsert(CacheRow row, SqliteTransaction tx) =>
        Exec(_db, """
            INSERT INTO rows(tbl, id, parent, kind, version, updated_at, deleted, data, secret, otp)
            VALUES ($t, $id, $p, $k, $v, $ts, $del, $data, $s, $o)
            ON CONFLICT(tbl, id) DO UPDATE SET parent = $p, kind = $k, version = $v, updated_at = $ts, deleted = $del,
              data = $data, secret = $s, otp = $o
            """, tx,
            ("$t", row.Table), ("$id", row.Id.ToString()), ("$p", row.Parent?.ToString()), ("$k", row.Kind), ("$v", row.Version),
            ("$ts", row.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)), ("$del", row.Deleted ? 1 : 0),
            ("$data", row.Data), ("$s", row.Secret), ("$o", row.Otp));

    private static List<CacheRow> ReadRows(SqliteCommand cmd)
    {
        var list = new List<CacheRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(ReadRow(r));
        return list;
    }

    private static CacheRow ReadRow(SqliteDataReader r) => new(
        r.GetString(0),
        Guid.Parse(r.GetString(1)),
        r.IsDBNull(2) ? null : Guid.Parse(r.GetString(2)),
        r.IsDBNull(3) ? null : r.GetString(3),
        r.GetInt64(4),
        DateTimeOffset.Parse(r.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
        r.GetInt64(6) != 0,
        (byte[])r[7],
        r.IsDBNull(8) ? null : (byte[])r[8],
        r.IsDBNull(9) ? null : (byte[])r[9]);

    private byte[]? GetMeta(string key)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as byte[];
    }

    private string? GetText(string key) => GetMeta(key) is { } b ? Encoding.UTF8.GetString(b) : null;

    private void SetMeta(string key, byte[]? value, SqliteTransaction? tx = null) =>
        Exec(_db, "INSERT INTO meta(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v", tx, ("$k", key), ("$v", value));

    private void SetText(string key, string? value, SqliteTransaction? tx = null) =>
        SetMeta(key, value is null ? null : Encoding.UTF8.GetBytes(value), tx);

    private static int Exec(SqliteConnection db, string sql, SqliteTransaction? tx = null, params (string Name, object? Value)[] args)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }
}
