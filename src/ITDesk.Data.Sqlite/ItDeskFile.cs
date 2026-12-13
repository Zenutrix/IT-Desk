using System.Globalization;
using System.Text.Json;
using ITDesk.Core;
using ITDesk.Crypto;
using ITDesk.Data.Common;
using Microsoft.Data.Sqlite;

namespace ITDesk.Data.Sqlite;

/// <summary>
/// <c>.itdesk</c>-Datei: SQLite-Datenbank, deren Inhalte auf Anwendungsebene verschlüsselt sind.
/// Im Klartext stehen nur IDs, Ordnerstruktur, Versionen und Zeitstempel; Namen, Hosts,
/// Benutzer, Notizen usw. liegen verschlüsselt in <c>data</c>, Passwörter getrennt in <c>secret</c>.
/// </summary>
public sealed class ItDeskFile : IDataSource, IBatchWrites
{
    public const string Extension = ".itdesk";
    private const int ApplicationId = 0x49544453; // "ITDS"
    /// <summary>
    /// Version des Dateiformats. 1 = Ordner/Sitzungen; 2 = OTP-Spalte und gemeinsame Bibliothek (<c>objects</c>:
    /// SSH-Schlüssel, Hervorhebungsregeln). Ältere Programmversionen lehnen neuere Dateien ab.
    /// </summary>
    public const int SchemaVersion = 2;

    /// <summary>
    /// Älteste Programmversion, die Dateien dieses Formats schreiben darf (Meta-Eintrag <c>min_app_version</c>).
    /// Anheben, wenn eine Änderung von älteren Versionen nicht verstanden würde (Contract-Phase, docs/UPDATES.md).
    /// </summary>
    public const string MinAppVersion = "0.1.0";

    /// <summary>Version des laufenden Programms; wird von der App beim Start gesetzt (null = keine Prüfung, z. B. Werkzeuge).</summary>
    public static string? ClientVersion { get; set; }

    private const string KindSshKey = RecordCodec.KindSshKey;
    private const string KindHighlight = RecordCodec.KindHighlight;
    private const string KindAttachment = RecordCodec.KindAttachment;

    private readonly SqliteConnection _db;
    private readonly Vault _vault;
    private readonly RecordCodec _codec;

    private ItDeskFile(string path, SqliteConnection db, Vault vault)
    {
        Location = path;
        _db = db;
        _vault = vault;
        _codec = new RecordCodec(vault, AuthorName);
    }

    /// <summary>Name, der bei neuen und geänderten Einträgen als Ersteller bzw. Bearbeiter gespeichert wird (Standard: Windows-Benutzer).</summary>
    public static string AuthorName { get; set; } = Environment.UserName;

    public string DisplayName => Path.GetFileNameWithoutExtension(Location);
    public string Location { get; }
    public DataSourceState State => DataSourceState.Local;
    public int PendingChanges => 0;

    // Eine lokale Datei ändert ihren Zustand nie.
    public event Action? StateChanged { add { } remove { } }
    public event Action? RemoteChanged { add { } remove { } }

    /// <summary>Legt eine neue, leere Datei an.</summary>
    public static Task<ItDeskFile> CreateAsync(string path, string masterPassword, CancellationToken ct = default) =>
        Task.Run(() => Create(path, masterPassword), ct);

    /// <summary>Öffnet eine bestehende Datei. Wirft <see cref="WrongPasswordException"/> bei falschem Passwort.</summary>
    public static Task<ItDeskFile> OpenAsync(string path, string masterPassword, CancellationToken ct = default) =>
        Task.Run(() => Open(path, masterPassword), ct);

    public static ItDeskFile Create(string path, string masterPassword)
    {
        if (File.Exists(path))
            throw new IOException($"Die Datei '{path}' existiert bereits.");

        var (vault, header) = Vault.Create(masterPassword);
        var db = Connect(path, SqliteOpenMode.ReadWriteCreate);
        try
        {
            using var tx = db.BeginTransaction();
            Exec(db, $"PRAGMA application_id = {ApplicationId}; PRAGMA user_version = {SchemaVersion};");
            Exec(db, """
                CREATE TABLE meta(key TEXT PRIMARY KEY, value BLOB NOT NULL);
                CREATE TABLE folders(
                    id TEXT PRIMARY KEY, parent_id TEXT, version INTEGER NOT NULL,
                    updated_at TEXT NOT NULL, deleted INTEGER NOT NULL DEFAULT 0, data BLOB NOT NULL);
                CREATE TABLE entries(
                    id TEXT PRIMARY KEY, folder_id TEXT, version INTEGER NOT NULL,
                    updated_at TEXT NOT NULL, deleted INTEGER NOT NULL DEFAULT 0, data BLOB NOT NULL, secret BLOB, otp BLOB);
                CREATE INDEX ix_folders_parent ON folders(parent_id);
                CREATE INDEX ix_entries_folder ON entries(folder_id);
                """);
            Exec(db, ObjectsTableSql);
            SetMeta(db, "format", "itdesk/1"u8.ToArray());
            SetMeta(db, "file_id", Guid.CreateVersion7().ToByteArray());
            SetMeta(db, "kdf", System.Text.Encoding.UTF8.GetBytes(header.Kdf));
            SetMeta(db, "kdf_salt", header.Salt);
            SetMeta(db, "kdf_mem_kib", BitConverter.GetBytes(header.MemoryKiB));
            SetMeta(db, "kdf_passes", BitConverter.GetBytes(header.Passes));
            SetMeta(db, "vault_key", header.WrappedKey);
            SetMeta(db, "min_app_version", System.Text.Encoding.UTF8.GetBytes(MinAppVersion));
            tx.Commit();
            return new ItDeskFile(path, db, vault);
        }
        catch
        {
            db.Dispose();
            vault.Dispose();
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch { /* Aufräumen best effort */ }
            throw;
        }
    }

    public static ItDeskFile Open(string path, string masterPassword)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Datei nicht gefunden.", path);

        var db = Connect(path, SqliteOpenMode.ReadWrite);
        try
        {
            if (Scalar<long>(db, "PRAGMA application_id") != ApplicationId)
                throw new InvalidDataSourceException("Die Datei ist keine IT-Desk-Datei.");
            if (Scalar<long>(db, "PRAGMA user_version") > SchemaVersion)
                throw new InvalidDataSourceException("Die Datei wurde mit einer neueren IT-Desk-Version erstellt.");
            CheckMinAppVersion(db);

            var header = new VaultHeader
            {
                Kdf = System.Text.Encoding.UTF8.GetString(GetMeta(db, "kdf")),
                Salt = GetMeta(db, "kdf_salt"),
                MemoryKiB = BitConverter.ToInt32(GetMeta(db, "kdf_mem_kib")),
                Passes = BitConverter.ToInt32(GetMeta(db, "kdf_passes")),
                WrappedKey = GetMeta(db, "vault_key"),
            };
            var vault = Vault.Unlock(masterPassword, header);
            try
            {
                // Erst nach erfolgreichem Entsperren migrieren – ein falsches Passwort verändert die Datei nie.
                Migrate(db, path);
            }
            catch
            {
                vault.Dispose();
                throw;
            }
            return new ItDeskFile(path, db, vault);
        }
        catch (SqliteException ex)
        {
            db.Dispose();
            throw new InvalidDataSourceException($"Die Datei kann nicht gelesen werden: {ex.Message}");
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public Task<IReadOnlyList<Folder>> GetFoldersAsync(CancellationToken ct = default)
    {
        var list = new List<Folder>();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT id, parent_id, version, updated_at, data FROM folders WHERE deleted = 0";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(_codec.DecodeFolder(Guid.Parse(r.GetString(0)), r.IsDBNull(1) ? null : Guid.Parse(r.GetString(1)),
                r.GetInt64(2), ParseTime(r.GetString(3)), (byte[])r[4]));
        }
        return Task.FromResult<IReadOnlyList<Folder>>(list);
    }

    public Task<IReadOnlyList<Entry>> GetEntriesAsync(CancellationToken ct = default)
    {
        var list = new List<Entry>();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT id, folder_id, version, updated_at, data, secret IS NOT NULL, otp IS NOT NULL FROM entries WHERE deleted = 0";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(_codec.DecodeEntry(Guid.Parse(r.GetString(0)), r.IsDBNull(1) ? null : Guid.Parse(r.GetString(1)),
                r.GetInt64(2), ParseTime(r.GetString(3)), (byte[])r[4], r.GetBoolean(5), r.GetBoolean(6)));
        }
        return Task.FromResult<IReadOnlyList<Entry>>(list);
    }

    /// <summary>
    /// Viele Änderungen in einer SQLite-Transaktion: statt eines Plattenzugriffs pro Eintrag nur einer pro Bündel.
    /// Befehle, die währenddessen über <c>_db.CreateCommand()</c> entstehen, laufen automatisch in dieser Transaktion.
    /// </summary>
    public IWriteBatch BeginBatch()
    {
        var tx = _db.BeginTransaction();
        _batchTx = tx;
        return new SqliteBatch(this, tx);
    }

    /// <summary>Offenes Bündel: Methoden mit eigener Transaktion schreiben dann darin mit (SQLite kennt keine verschachtelten).</summary>
    private SqliteTransaction? _batchTx;

    /// <summary>Eigene Transaktion oder die des offenen Bündels; <c>Own</c> sagt, ob der Aufrufer sie abschließt.</summary>
    private (SqliteTransaction Tx, bool Own) Transaction() => _batchTx is { } open ? (open, false) : (_db.BeginTransaction(), true);

    private sealed class SqliteBatch(ItDeskFile owner, SqliteTransaction tx) : IWriteBatch
    {
        public void Commit() => tx.Commit();

        public void Dispose()
        {
            tx.Dispose(); // ohne Commit: Rollback
            if (ReferenceEquals(owner._batchTx, tx)) owner._batchTx = null;
        }
    }

    public Task SaveFolderAsync(Folder folder, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folder.Name)) throw new ArgumentException("Der Ordner braucht einen Namen.");
        if (folder.ParentId == folder.Id) throw new ArgumentException("Ein Ordner kann nicht in sich selbst liegen.");

        _codec.Touch(folder);
        var data = _codec.EncodeFolder(folder);

        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO folders(id, parent_id, version, updated_at, data) VALUES ($id, $parent, $ver, $ts, $data)
            ON CONFLICT(id) DO UPDATE SET parent_id = $parent, version = $ver, updated_at = $ts, data = $data, deleted = 0
            """;
        cmd.Parameters.AddWithValue("$id", folder.Id.ToString());
        cmd.Parameters.AddWithValue("$parent", (object?)folder.ParentId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ver", folder.Version);
        cmd.Parameters.AddWithValue("$ts", FormatTime(folder.UpdatedAt));
        cmd.Parameters.AddWithValue("$data", data);
        cmd.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    public Task DeleteFolderAsync(Guid folderId, CancellationToken ct = default)
    {
        using var tx = _db.BeginTransaction();
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        // Rekursiv alle Unterordner ermitteln und samt Einträgen als gelöscht markieren (Tombstones für den Sync).
        cmd.CommandText = """
            WITH RECURSIVE sub(id) AS (
                SELECT $id UNION ALL SELECT f.id FROM folders f JOIN sub ON f.parent_id = sub.id WHERE f.deleted = 0)
            UPDATE entries SET deleted = 1, version = version + 1, updated_at = $ts, secret = NULL
                WHERE folder_id IN (SELECT id FROM sub) AND deleted = 0;
            WITH RECURSIVE sub(id) AS (
                SELECT $id UNION ALL SELECT f.id FROM folders f JOIN sub ON f.parent_id = sub.id WHERE f.deleted = 0)
            UPDATE folders SET deleted = 1, version = version + 1, updated_at = $ts
                WHERE id IN (SELECT id FROM sub);
            """;
        cmd.Parameters.AddWithValue("$id", folderId.ToString());
        cmd.Parameters.AddWithValue("$ts", FormatTime(DateTimeOffset.UtcNow));
        cmd.ExecuteNonQuery();
        tx.Commit();
        DeleteOrphanAttachments();
        return Task.CompletedTask;
    }

    public Task SaveEntryAsync(Entry entry, PasswordChange password, PasswordChange otp = default, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(entry.Name)) throw new ArgumentException("Die Sitzung braucht einen Namen.");
        if (entry.JumpHostId == entry.Id) throw new ArgumentException("Eine Sitzung kann nicht ihr eigener Jump-Host sein.");

        _codec.Touch(entry);
        var data = _codec.EncodeEntry(entry);

        using var cmd = _db.CreateCommand();
        var secretSql = password.Kind switch
        {
            PasswordChangeKind.Set => ", secret = $secret",
            PasswordChangeKind.Clear => ", secret = NULL",
            _ => "",
        };
        var otpSql = otp.Kind switch
        {
            PasswordChangeKind.Set => ", otp = $otp",
            PasswordChangeKind.Clear => ", otp = NULL",
            _ => "",
        };
        cmd.CommandText = $"""
            INSERT INTO entries(id, folder_id, version, updated_at, data, secret, otp) VALUES ($id, $folder, $ver, $ts, $data, $secret, $otp)
            ON CONFLICT(id) DO UPDATE SET folder_id = $folder, version = $ver, updated_at = $ts, data = $data, deleted = 0{secretSql}{otpSql}
            """;
        cmd.Parameters.AddWithValue("$id", entry.Id.ToString());
        cmd.Parameters.AddWithValue("$folder", (object?)entry.FolderId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ver", entry.Version);
        cmd.Parameters.AddWithValue("$ts", FormatTime(entry.UpdatedAt));
        cmd.Parameters.AddWithValue("$data", data);
        cmd.Parameters.AddWithValue("$secret", password.Kind == PasswordChangeKind.Set
            ? (object?)_codec.EncodeSecret(entry.Id, password.Value) ?? DBNull.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$otp", otp.Kind == PasswordChangeKind.Set
            ? (object?)_codec.EncodeOtp(entry.Id, otp.Value) ?? DBNull.Value : DBNull.Value);
        cmd.ExecuteNonQuery();
        RecordCodec.ApplySecretFlags(entry, password, otp);
        return Task.CompletedTask;
    }

    public Task<string?> GetOtpAsync(Guid entryId, CancellationToken ct = default)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT otp FROM entries WHERE id = $id AND deleted = 0";
        cmd.Parameters.AddWithValue("$id", entryId.ToString());
        return Task.FromResult(cmd.ExecuteScalar() is byte[] blob ? _codec.DecodeOtp(entryId, blob) : null);
    }

    // ---- Gemeinsame Bibliothek: SSH-Schlüssel ------------------------------------------

    public Task<IReadOnlyList<SshKey>> GetSshKeysAsync(CancellationToken ct = default)
    {
        var list = ReadObjects(KindSshKey).Select(o => _codec.DecodeSshKey(o.Id, o.Version, o.Updated, o.Data, o.HasSecret)).ToList();
        return Task.FromResult<IReadOnlyList<SshKey>>(list);
    }

    public Task SaveSshKeyAsync(SshKey key, SshKeySecret? secret, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key.Name)) throw new ArgumentException("Der Schlüssel braucht einen Namen.");
        if (secret is null && !ObjectExists(KindSshKey, key.Id)) throw new ArgumentException("Für einen neuen Schlüssel fehlt der private Schlüssel.");
        if (secret is not null) key.HasPassphrase = !string.IsNullOrEmpty(secret.Passphrase);

        _codec.Touch(key);
        var data = _codec.EncodeSshKey(key);
        var secretBlob = secret is null ? null : _codec.EncodeSshKeySecret(key.Id, secret);
        WriteObject(KindSshKey, key, data, secretBlob, updateSecret: secret is not null);
        return Task.CompletedTask;
    }

    public Task DeleteSshKeyAsync(Guid keyId, CancellationToken ct = default)
    {
        DeleteObject(KindSshKey, keyId);
        return Task.CompletedTask;
    }

    public Task<SshKeySecret?> GetSshKeySecretAsync(Guid keyId, CancellationToken ct = default)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT secret FROM objects WHERE id = $id AND kind = $kind AND deleted = 0";
        cmd.Parameters.AddWithValue("$id", keyId.ToString());
        cmd.Parameters.AddWithValue("$kind", KindSshKey);
        if (cmd.ExecuteScalar() is not byte[] blob) return Task.FromResult<SshKeySecret?>(null);
        return Task.FromResult<SshKeySecret?>(_codec.DecodeSshKeySecret(keyId, blob));
    }

    // ---- Anhänge ----------------------------------------------------------------------

    public Task<IReadOnlyList<Attachment>> GetAttachmentsAsync(Guid entryId, CancellationToken ct = default)
    {
        var list = ReadObjects(KindAttachment)
            .Select(o => _codec.DecodeAttachment(o.Id, o.Version, o.Updated, o.Data))
            .Where(a => a.EntryId == entryId)
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return Task.FromResult<IReadOnlyList<Attachment>>(list);
    }

    public Task SaveAttachmentAsync(Attachment attachment, byte[]? content, CancellationToken ct = default)
    {
        RecordCodec.ValidateAttachment(attachment, content, ObjectExists(KindAttachment, attachment.Id));
        if (!EntryExists(attachment.EntryId)) throw new ArgumentException("Die Sitzung zu diesem Anhang gibt es nicht (mehr).");
        _codec.Touch(attachment);
        var blob = content is null ? null : _codec.EncodeAttachmentContent(attachment.Id, content);
        WriteObject(KindAttachment, attachment, _codec.EncodeAttachment(attachment), blob, updateSecret: content is not null);
        return Task.CompletedTask;
    }

    public Task<byte[]?> GetAttachmentContentAsync(Guid attachmentId, CancellationToken ct = default)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT secret FROM objects WHERE id = $id AND kind = $kind AND deleted = 0";
        cmd.Parameters.AddWithValue("$id", attachmentId.ToString());
        cmd.Parameters.AddWithValue("$kind", KindAttachment);
        return Task.FromResult(cmd.ExecuteScalar() is byte[] blob ? _codec.DecodeAttachmentContent(attachmentId, blob) : null);
    }

    public Task DeleteAttachmentAsync(Guid attachmentId, CancellationToken ct = default)
    {
        DeleteObject(KindAttachment, attachmentId);
        return Task.CompletedTask;
    }

    private bool EntryExists(Guid entryId)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM entries WHERE id = $id AND deleted = 0";
        cmd.Parameters.AddWithValue("$id", entryId.ToString());
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>Anhänge gelöschter Sitzungen mitlöschen (nach dem Löschen von Sitzungen oder Ordnern).</summary>
    private void DeleteOrphanAttachments()
    {
        foreach (var o in ReadObjects(KindAttachment))
            if (!EntryExists(_codec.DecodeAttachment(o.Id, o.Version, o.Updated, o.Data).EntryId)) DeleteObject(KindAttachment, o.Id);
    }

    // ---- Gemeinsame Bibliothek: Hervorhebungsregeln ------------------------------------

    public Task<IReadOnlyList<HighlightSet>> GetHighlightSetsAsync(CancellationToken ct = default)
    {
        var list = ReadObjects(KindHighlight).Select(o => _codec.DecodeHighlightSet(o.Id, o.Version, o.Updated, o.Data)).ToList();
        return Task.FromResult<IReadOnlyList<HighlightSet>>(list);
    }

    public Task SaveHighlightSetAsync(HighlightSet set, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(set.Name)) throw new ArgumentException("Das Regelset braucht einen Namen.");
        if (set.IsPersonal) throw new ArgumentException("Persönliche Regelsets werden lokal gespeichert, nicht in der Datenquelle.");

        // Nur ein Standard: bei den anderen Sets das Kennzeichen entfernen.
        var others = set.IsDefault ? GetHighlightSetsAsync(ct).Result.Where(s => s.IsDefault && s.Id != set.Id).ToList() : [];
        var (tx, own) = Transaction();
        try
        {
            foreach (var other in others)
            {
                other.IsDefault = false;
                WriteHighlight(other, tx);
            }
            WriteHighlight(set, tx);
            if (own) tx.Commit();
        }
        finally
        {
            if (own) tx.Dispose();
        }
        return Task.CompletedTask;
    }

    private void WriteHighlight(HighlightSet set, SqliteTransaction tx)
    {
        _codec.Touch(set);
        WriteObject(KindHighlight, set, _codec.EncodeHighlightSet(set), null, updateSecret: false, tx);
    }

    public Task DeleteHighlightSetAsync(Guid setId, CancellationToken ct = default)
    {
        DeleteObject(KindHighlight, setId);
        return Task.CompletedTask;
    }




    // ---- Objekte (generische Tabelle) --------------------------------------------------

    private const string ObjectsTableSql = """
        CREATE TABLE IF NOT EXISTS objects(
            id TEXT PRIMARY KEY, kind TEXT NOT NULL, version INTEGER NOT NULL,
            updated_at TEXT NOT NULL, deleted INTEGER NOT NULL DEFAULT 0, data BLOB NOT NULL, secret BLOB);
        CREATE INDEX IF NOT EXISTS ix_objects_kind ON objects(kind);
        """;

    private List<(Guid Id, long Version, DateTimeOffset Updated, byte[] Data, bool HasSecret)> ReadObjects(string kind)
    {
        var list = new List<(Guid, long, DateTimeOffset, byte[], bool)>();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT id, version, updated_at, data, secret IS NOT NULL FROM objects WHERE kind = $kind AND deleted = 0";
        cmd.Parameters.AddWithValue("$kind", kind);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((Guid.Parse(r.GetString(0)), r.GetInt64(1), ParseTime(r.GetString(2)), (byte[])r[3], r.GetBoolean(4)));
        return list;
    }

    private bool ObjectExists(string kind, Guid id)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM objects WHERE id = $id AND kind = $kind AND deleted = 0";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$kind", kind);
        return cmd.ExecuteScalar() is not null;
    }

    private void WriteObject(string kind, ItemBase item, byte[] data, byte[]? secret, bool updateSecret, SqliteTransaction? tx = null)
    {
        using var cmd = _db.CreateCommand();
        if (tx is not null) cmd.Transaction = tx;
        cmd.CommandText = $"""
            INSERT INTO objects(id, kind, version, updated_at, data, secret) VALUES ($id, $kind, $ver, $ts, $data, $secret)
            ON CONFLICT(id) DO UPDATE SET version = $ver, updated_at = $ts, data = $data, deleted = 0{(updateSecret ? ", secret = $secret" : "")}
            WHERE objects.kind = $kind
            """;
        cmd.Parameters.AddWithValue("$id", item.Id.ToString());
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$ver", item.Version);
        cmd.Parameters.AddWithValue("$ts", FormatTime(item.UpdatedAt));
        cmd.Parameters.AddWithValue("$data", data);
        cmd.Parameters.AddWithValue("$secret", (object?)secret ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private void DeleteObject(string kind, Guid id)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "UPDATE objects SET deleted = 1, version = version + 1, updated_at = $ts, secret = NULL WHERE id = $id AND kind = $kind";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$ts", FormatTime(DateTimeOffset.UtcNow));
        cmd.ExecuteNonQuery();
    }

    // ---- Migration ---------------------------------------------------------------------

    /// <summary>Pfad der Sicherung, die vor einer Formatumstellung angelegt wird.</summary>
    public static string BackupPath(string path, long fromVersion) => $"{path}.v{fromVersion}.bak";

    /// <summary>
    /// Hebt ältere Dateien auf <see cref="SchemaVersion"/> an. Vorher wird eine vollständige Kopie angelegt
    /// (<c>datei.itdesk.v1.bak</c>); die Umstellung selbst läuft in einer Transaktion.
    /// </summary>
    private static void Migrate(SqliteConnection db, string path)
    {
        var version = Scalar<long>(db, "PRAGMA user_version");
        if (version >= SchemaVersion) return;

        var backup = BackupPath(path, version);
        if (!File.Exists(backup))
        {
            using var b = db.CreateCommand();
            b.CommandText = "VACUUM INTO $path";
            b.Parameters.AddWithValue("$path", backup);
            b.ExecuteNonQuery();
        }

        using var tx = db.BeginTransaction();
        if (version < 2)
        {
            Exec(db, "ALTER TABLE entries ADD COLUMN otp BLOB;", tx);
            Exec(db, ObjectsTableSql, tx);
        }
        Exec(db, $"PRAGMA user_version = {SchemaVersion};", tx);
        Exec(db, "INSERT OR REPLACE INTO meta(key, value) VALUES ('min_app_version', CAST('" + MinAppVersion + "' AS BLOB));", tx);
        tx.Commit();
    }

    /// <summary>Ältere Programmversionen dürfen eine bereits angehobene Datei nicht mehr öffnen (und damit nicht beschädigen).</summary>
    private static void CheckMinAppVersion(SqliteConnection db)
    {
        if (ClientVersion is null || !ITDesk.Core.Updates.AppVersion.TryParse(ClientVersion, out var client)) return;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = 'min_app_version'";
        if (cmd.ExecuteScalar() is not byte[] raw) return;
        var text = System.Text.Encoding.UTF8.GetString(raw);
        if (ITDesk.Core.Updates.AppVersion.TryParse(text, out var min) && !client.MeetsMinimum(min))
            throw new ClientTooOldException($"Diese Datei erfordert IT-Desk {min} oder neuer (installiert: {client}). Bitte IT-Desk aktualisieren (Hilfe → Nach Updates suchen).", min.ToString());
    }

    public Task DeleteEntryAsync(Guid entryId, CancellationToken ct = default)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "UPDATE entries SET deleted = 1, version = version + 1, updated_at = $ts, secret = NULL WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", entryId.ToString());
        cmd.Parameters.AddWithValue("$ts", FormatTime(DateTimeOffset.UtcNow));
        cmd.ExecuteNonQuery();
        DeleteOrphanAttachments();
        return Task.CompletedTask;
    }

    public Task<string?> GetPasswordAsync(Guid entryId, CancellationToken ct = default)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT secret FROM entries WHERE id = $id AND deleted = 0";
        cmd.Parameters.AddWithValue("$id", entryId.ToString());
        return Task.FromResult(cmd.ExecuteScalar() is byte[] blob ? _codec.DecodeSecret(entryId, blob) : null);
    }

    public ValueTask DisposeAsync()
    {
        _vault.Dispose();
        _db.Dispose();
        return ValueTask.CompletedTask;
    }

    // ---- Hilfsfunktionen -------------------------------------------------------------








    private static string FormatTime(DateTimeOffset t) => t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string s) =>
        DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false, // Datei nach dem Schließen sofort freigeben
        }.ToString();
        var db = new SqliteConnection(cs);
        try
        {
            db.Open();
            Exec(db, "PRAGMA foreign_keys = ON; PRAGMA synchronous = FULL; PRAGMA secure_delete = ON;");
            return db;
        }
        catch (SqliteException ex)
        {
            db.Dispose();
            throw new InvalidDataSourceException($"Die Datei kann nicht gelesen werden: {ex.Message}");
        }
    }

    private static void Exec(SqliteConnection db, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = db.CreateCommand();
        if (tx is not null) cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static T Scalar<T>(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return (T)Convert.ChangeType(cmd.ExecuteScalar()!, typeof(T), CultureInfo.InvariantCulture);
    }

    private static void SetMeta(SqliteConnection db, string key, byte[] value)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO meta(key, value) VALUES ($k, $v)";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    private static byte[] GetMeta(SqliteConnection db, string key)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as byte[] ?? throw new InvalidDataSourceException($"Die Datei ist unvollständig (fehlt: {key}).");
    }
}
