using System.Globalization;
using System.Text.Json;
using ITDesk.Core;
using ITDesk.Crypto;
using Microsoft.Data.Sqlite;

namespace ITDesk.Data.Sqlite;

/// <summary>
/// <c>.itdesk</c>-Datei: SQLite-Datenbank, deren Inhalte auf Anwendungsebene verschlüsselt sind.
/// Im Klartext stehen nur IDs, Ordnerstruktur, Versionen und Zeitstempel; Namen, Hosts,
/// Benutzer, Notizen usw. liegen verschlüsselt in <c>data</c>, Passwörter getrennt in <c>secret</c>.
/// </summary>
public sealed class ItDeskFile : IDataSource
{
    public const string Extension = ".itdesk";
    private const int ApplicationId = 0x49544453; // "ITDS"
    private const int SchemaVersion = 1;

    private readonly SqliteConnection _db;
    private readonly Vault _vault;
    private readonly string _user = Environment.UserName;

    private ItDeskFile(string path, SqliteConnection db, Vault vault)
    {
        Location = path;
        _db = db;
        _vault = vault;
    }

    public string DisplayName => Path.GetFileNameWithoutExtension(Location);
    public string Location { get; }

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
                    updated_at TEXT NOT NULL, deleted INTEGER NOT NULL DEFAULT 0, data BLOB NOT NULL, secret BLOB);
                CREATE INDEX ix_folders_parent ON folders(parent_id);
                CREATE INDEX ix_entries_folder ON entries(folder_id);
                """);
            SetMeta(db, "format", "itdesk/1"u8.ToArray());
            SetMeta(db, "file_id", Guid.CreateVersion7().ToByteArray());
            SetMeta(db, "kdf", System.Text.Encoding.UTF8.GetBytes(header.Kdf));
            SetMeta(db, "kdf_salt", header.Salt);
            SetMeta(db, "kdf_mem_kib", BitConverter.GetBytes(header.MemoryKiB));
            SetMeta(db, "kdf_passes", BitConverter.GetBytes(header.Passes));
            SetMeta(db, "vault_key", header.WrappedKey);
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

            var header = new VaultHeader
            {
                Kdf = System.Text.Encoding.UTF8.GetString(GetMeta(db, "kdf")),
                Salt = GetMeta(db, "kdf_salt"),
                MemoryKiB = BitConverter.ToInt32(GetMeta(db, "kdf_mem_kib")),
                Passes = BitConverter.ToInt32(GetMeta(db, "kdf_passes")),
                WrappedKey = GetMeta(db, "vault_key"),
            };
            var vault = Vault.Unlock(masterPassword, header);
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
            var id = Guid.Parse(r.GetString(0));
            var p = Deserialize(_vault.Decrypt((byte[])r[4], FolderPurpose(id)), PayloadJsonContext.Default.FolderPayload);
            list.Add(new Folder
            {
                Id = id,
                ParentId = r.IsDBNull(1) ? null : Guid.Parse(r.GetString(1)),
                Version = r.GetInt64(2),
                UpdatedAt = ParseTime(r.GetString(3)),
                Name = p.Name,
                CreatedAt = p.CreatedAt,
                CreatedBy = p.CreatedBy,
                UpdatedBy = p.UpdatedBy,
            });
        }
        return Task.FromResult<IReadOnlyList<Folder>>(list);
    }

    public Task<IReadOnlyList<Entry>> GetEntriesAsync(CancellationToken ct = default)
    {
        var list = new List<Entry>();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT id, folder_id, version, updated_at, data, secret IS NOT NULL FROM entries WHERE deleted = 0";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = Guid.Parse(r.GetString(0));
            var p = Deserialize(_vault.Decrypt((byte[])r[4], EntryPurpose(id)), PayloadJsonContext.Default.EntryPayload);
            list.Add(new Entry
            {
                Id = id,
                FolderId = r.IsDBNull(1) ? null : Guid.Parse(r.GetString(1)),
                Version = r.GetInt64(2),
                UpdatedAt = ParseTime(r.GetString(3)),
                HasPassword = r.GetBoolean(5),
                Name = p.Name,
                Type = p.Type,
                Host = p.Host,
                Port = p.Port,
                Username = p.Username,
                Domain = p.Domain,
                Url = p.Url,
                Description = p.Description,
                Notes = p.Notes,
                IsFavorite = p.IsFavorite,
                CreatedAt = p.CreatedAt,
                CreatedBy = p.CreatedBy,
                UpdatedBy = p.UpdatedBy,
            });
        }
        return Task.FromResult<IReadOnlyList<Entry>>(list);
    }

    public Task SaveFolderAsync(Folder folder, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folder.Name)) throw new ArgumentException("Der Ordner braucht einen Namen.");
        if (folder.ParentId == folder.Id) throw new ArgumentException("Ein Ordner kann nicht in sich selbst liegen.");

        Touch(folder);
        var data = Serialize(new FolderPayload
        {
            Name = folder.Name.Trim(),
            CreatedAt = folder.CreatedAt,
            CreatedBy = folder.CreatedBy,
            UpdatedBy = folder.UpdatedBy,
        }, PayloadJsonContext.Default.FolderPayload, FolderPurpose(folder.Id));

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
        return Task.CompletedTask;
    }

    public Task SaveEntryAsync(Entry entry, PasswordChange password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(entry.Name)) throw new ArgumentException("Die Sitzung braucht einen Namen.");

        Touch(entry);
        var data = Serialize(new EntryPayload
        {
            Name = entry.Name.Trim(),
            Type = entry.Type,
            Host = Clean(entry.Host),
            Port = entry.Port,
            Username = Clean(entry.Username),
            Domain = Clean(entry.Domain),
            Url = Clean(entry.Url),
            Description = Clean(entry.Description),
            Notes = string.IsNullOrWhiteSpace(entry.Notes) ? null : entry.Notes,
            IsFavorite = entry.IsFavorite,
            CreatedAt = entry.CreatedAt,
            CreatedBy = entry.CreatedBy,
            UpdatedBy = entry.UpdatedBy,
        }, PayloadJsonContext.Default.EntryPayload, EntryPurpose(entry.Id));

        using var cmd = _db.CreateCommand();
        var secretSql = password.Kind switch
        {
            PasswordChangeKind.Set => ", secret = $secret",
            PasswordChangeKind.Clear => ", secret = NULL",
            _ => "",
        };
        cmd.CommandText = $"""
            INSERT INTO entries(id, folder_id, version, updated_at, data, secret) VALUES ($id, $folder, $ver, $ts, $data, $secret)
            ON CONFLICT(id) DO UPDATE SET folder_id = $folder, version = $ver, updated_at = $ts, data = $data, deleted = 0{secretSql}
            """;
        cmd.Parameters.AddWithValue("$id", entry.Id.ToString());
        cmd.Parameters.AddWithValue("$folder", (object?)entry.FolderId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ver", entry.Version);
        cmd.Parameters.AddWithValue("$ts", FormatTime(entry.UpdatedAt));
        cmd.Parameters.AddWithValue("$data", data);
        cmd.Parameters.AddWithValue("$secret", password.Kind == PasswordChangeKind.Set && !string.IsNullOrEmpty(password.Value)
            ? _vault.EncryptString(password.Value, SecretPurpose(entry.Id))
            : DBNull.Value);
        cmd.ExecuteNonQuery();

        if (password.Kind == PasswordChangeKind.Set) entry.HasPassword = !string.IsNullOrEmpty(password.Value);
        else if (password.Kind == PasswordChangeKind.Clear) entry.HasPassword = false;
        return Task.CompletedTask;
    }

    public Task DeleteEntryAsync(Guid entryId, CancellationToken ct = default)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "UPDATE entries SET deleted = 1, version = version + 1, updated_at = $ts, secret = NULL WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", entryId.ToString());
        cmd.Parameters.AddWithValue("$ts", FormatTime(DateTimeOffset.UtcNow));
        cmd.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    public Task<string?> GetPasswordAsync(Guid entryId, CancellationToken ct = default)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT secret FROM entries WHERE id = $id AND deleted = 0";
        cmd.Parameters.AddWithValue("$id", entryId.ToString());
        return Task.FromResult(cmd.ExecuteScalar() is byte[] blob ? _vault.DecryptString(blob, SecretPurpose(entryId)) : null);
    }

    public ValueTask DisposeAsync()
    {
        _vault.Dispose();
        _db.Dispose();
        return ValueTask.CompletedTask;
    }

    // ---- Hilfsfunktionen -------------------------------------------------------------

    private static string FolderPurpose(Guid id) => $"folder:{id}";
    private static string EntryPurpose(Guid id) => $"entry:{id}";
    private static string SecretPurpose(Guid id) => $"secret:{id}";

    private void Touch(ItemBase item)
    {
        var now = DateTimeOffset.UtcNow;
        if (item.Version == 0)
        {
            item.CreatedAt = now;
            item.CreatedBy ??= _user;
        }
        item.Version++;
        item.UpdatedAt = now;
        item.UpdatedBy = _user;
    }

    private byte[] Serialize<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info, string purpose)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value, info);
        try { return _vault.Encrypt(json, purpose); }
        finally { Array.Clear(json); }
    }

    private static T Deserialize<T>(byte[] json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
    {
        try { return JsonSerializer.Deserialize(json, info) ?? throw new InvalidDataSourceException("Leerer Datensatz."); }
        finally { Array.Clear(json); }
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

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

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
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
