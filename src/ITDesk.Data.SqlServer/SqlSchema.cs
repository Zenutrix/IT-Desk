using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ITDesk.Core;
using ITDesk.Data.Server;
using Microsoft.Data.SqlClient;

namespace ITDesk.Data.SqlServer;

/// <summary>
/// Schema <c>itdesk</c> in einer SQL-Server-Datenbank (eigenständige Datenbank, CONTAINMENT = PARTIAL). Benutzer sind
/// Datenbankbenutzer mit Passwort – sie existieren nur in dieser Datenbank, Administratoren brauchen keine Serverrechte.
/// Änderungen kommen ausschließlich als neue, nummerierte Migration dazu (Prüfsumme wird kontrolliert).
/// </summary>
public static partial class SqlSchema
{
    /// <summary>Schema-Stand, den dieses Programm erwartet und anlegen kann.</summary>
    public const int CurrentVersion = 11;

    /// <summary>Schema-Stand, den dieser Client dem Server meldet (Versionssperre per Row-Level-Security).</summary>
    public const int ClientSchema = 5;

    /// <summary>Mindestversion des Programms für Datenbanken mit diesem Schema.</summary>
    public const string MinAppVersion = "0.1.0";

    /// <summary>Mindestversion: SQL Server 2016 SP1 (Row-Level-Security, SESSION_CONTEXT, CREATE OR ALTER).</summary>
    public const int MinMajorVersion = 13;

    internal const string VaultLock = "itdesk_vault";
    internal const string MigrationLock = "itdesk_migration";

    internal sealed record Migration(int Version, string Template)
    {
        public string Checksum => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Template.ReplaceLineEndings("\n"))))[..16];

        /// <summary>Einzelne Batches (getrennt durch Zeilen mit <c>GO</c>).</summary>
        public IEnumerable<string> Batches => GoRegex().Split(Template.ReplaceLineEndings("\n"))
            .Select(b => b.Trim()).Where(b => b.Length > 0);
    }

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline)]
    private static partial Regex GoRegex();

    internal static readonly Migration[] Migrations = [new(1, Migration1.Replace("{{MIN_APP_VERSION}}", MinAppVersion)), new(2, Migration2), new(3, Migration3), new(4, Migration4), new(5, Migration5), new(6, Migration6), new(7, Migration7), new(8, Migration8), new(9, Migration9), new(10, Migration10), new(11, Migration11)];

    /// <summary>Spielt fehlende Migrationen ein (mit Sperre, damit zwei Clients nicht gleichzeitig migrieren).</summary>
    /// <param name="upToVersion">Nur für Tests: höchstens bis zu diesem Stand einspielen (ältere Datenbank nachstellen).</param>
    internal static async Task MigrateAsync(SqlConnection conn, IProgress<string>? progress, CancellationToken ct, int? upToVersion = null)
    {
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        await AppLockAsync(conn, tx, MigrationLock, exclusive: true, ct);

        var applied = new Dictionary<int, string>();
        if (await ServerBackend.ScalarAsync<int>(conn, tx, "SELECT CASE WHEN OBJECT_ID(N'itdesk.migrations') IS NULL THEN 0 ELSE 1 END", ct) == 1)
        {
            await using var cmd = ServerBackend.Command(conn, tx, "SELECT version, checksum FROM itdesk.migrations");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) applied[r.GetInt32(0)] = r.GetString(1);
        }

        // Neuere Datenbank als dieses Programm: nichts anfassen (ein altes Programm darf ein neueres Schema nie verändern).
        if (applied.Count > 0 && applied.Keys.Max() > Migrations[^1].Version)
            throw new DataSourceSetupException($"Die Datenbank hat Schema-Stand {applied.Keys.Max()}, dieses Programm kennt nur bis {Migrations[^1].Version}. Bitte zuerst IT-Desk aktualisieren – an der Datenbank wurde nichts verändert.");

        foreach (var m in Migrations)
        {
            if (upToVersion is { } max && m.Version > max) break;
            if (applied.TryGetValue(m.Version, out var sum))
            {
                if (sum != m.Checksum)
                    throw new DataSourceSetupException($"Migration {m.Version} auf dem Server weicht von dieser Programmversion ab (Prüfsumme). Bitte nicht manuell am Schema ändern.");
                continue;
            }
            progress?.Report($"Schema-Stand {m.Version} wird eingerichtet …");
            foreach (var batch in m.Batches) await ServerBackend.ExecAsync(conn, tx, batch, ct);
            await using var ins = ServerBackend.Command(conn, tx,
                "INSERT INTO itdesk.migrations(version, checksum) VALUES (@v, @c); UPDATE itdesk.schema_info SET schema_version = @v WHERE id = 1");
            ServerBackend.Add(ins, "v", m.Version, System.Data.DbType.Int32);
            ServerBackend.Add(ins, "c", m.Checksum, System.Data.DbType.String);
            await ins.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>Gesamtes Schema als T-SQL (Batches mit GO getrennt, für sqlcmd/SSMS).</summary>
    internal static string RenderAll()
    {
        var sb = new StringBuilder();
        foreach (var m in Migrations)
        {
            sb.Append("-- Migration ").Append(m.Version).Append('\n');
            foreach (var b in m.Batches) sb.Append(b).Append("\nGO\n");
            sb.Append($"INSERT INTO itdesk.migrations(version, checksum) VALUES ({m.Version}, N'{m.Checksum}');\n");
            sb.Append($"UPDATE itdesk.schema_info SET schema_version = {m.Version} WHERE id = 1;\nGO\n\n");
        }
        return sb.ToString();
    }

    internal static async Task AppLockAsync(SqlConnection conn, SqlTransaction tx, string resource, bool exclusive, CancellationToken ct)
    {
        await using var cmd = ServerBackend.Command(conn, tx, """
            DECLARE @r int;
            EXEC @r = sp_getapplock @Resource = @res, @LockMode = @mode, @LockOwner = 'Transaction', @LockTimeout = 30000;
            SELECT @r;
            """);
        ServerBackend.Add(cmd, "res", resource, System.Data.DbType.String);
        ServerBackend.Add(cmd, "mode", exclusive ? "Exclusive" : "Shared", System.Data.DbType.String);
        var result = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        if (result < 0) throw new DataSourceException("Die Datenbank ist gerade durch einen anderen Vorgang gesperrt. Bitte gleich noch einmal versuchen.");
    }

    /// <summary>Bezeichner in eckigen Klammern.</summary>
    public static string Ident(string name) => "[" + name.Replace("]", "]]") + "]";

    /// <summary>Unicode-Literal.</summary>
    public static string Literal(string value) => "N'" + value.Replace("'", "''") + "'";

    // ───────────────────────────── Migration 1 ─────────────────────────────
    // Achtung: nach Veröffentlichung nie mehr ändern (Prüfsumme) – Änderungen als Migration 2, 3 … anhängen.

    private const string Migration1 = """
        IF DATABASE_PRINCIPAL_ID(N'itdesk_readonly') IS NULL CREATE ROLE itdesk_readonly;
        IF DATABASE_PRINCIPAL_ID(N'itdesk_user') IS NULL CREATE ROLE itdesk_user;
        IF DATABASE_PRINCIPAL_ID(N'itdesk_admin') IS NULL CREATE ROLE itdesk_admin;
        ALTER ROLE itdesk_readonly ADD MEMBER itdesk_user;
        ALTER ROLE itdesk_user ADD MEMBER itdesk_admin;
        GO
        CREATE SCHEMA itdesk AUTHORIZATION dbo;
        GO
        CREATE TABLE itdesk.schema_info(
          id int NOT NULL CONSTRAINT pk_schema_info PRIMARY KEY DEFAULT 1 CONSTRAINT ck_schema_info_id CHECK (id = 1),
          schema_version int NOT NULL,
          min_client_schema int NOT NULL,
          min_app_version nvarchar(32) NOT NULL,
          role_prefix nvarchar(64) NOT NULL,
          created_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET());
        INSERT INTO itdesk.schema_info(schema_version, min_client_schema, min_app_version, role_prefix)
          VALUES (0, 1, N'{{MIN_APP_VERSION}}', N'itdesk');

        CREATE TABLE itdesk.migrations(
          version int NOT NULL CONSTRAINT pk_migrations PRIMARY KEY,
          checksum nvarchar(64) NOT NULL,
          applied_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET(),
          applied_by nvarchar(128) NOT NULL DEFAULT USER_NAME());

        -- Team-Schlüssel: nur Generation und Prüfwert; der Schlüssel selbst liegt pro Benutzer verpackt in users.vault_key.
        CREATE TABLE itdesk.vault(
          id int NOT NULL CONSTRAINT pk_vault PRIMARY KEY DEFAULT 1 CONSTRAINT ck_vault_id CHECK (id = 1),
          key_generation int NOT NULL,
          check_blob varbinary(max) NOT NULL,
          updated_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET(),
          updated_by nvarchar(128) NOT NULL DEFAULT USER_NAME(),
          rv rowversion NOT NULL);

        CREATE TABLE itdesk.users(
          login nvarchar(64) NOT NULL CONSTRAINT pk_users PRIMARY KEY,
          display_name nvarchar(200) NULL,
          role nvarchar(16) NOT NULL CONSTRAINT ck_users_role CHECK (role IN (N'admin', N'user', N'readonly')),
          public_key varbinary(32) NOT NULL CONSTRAINT ck_users_pub CHECK (DATALENGTH(public_key) = 32),
          private_key varbinary(max) NOT NULL,
          kdf_salt varbinary(max) NOT NULL,
          kdf_mem int NOT NULL,
          kdf_passes int NOT NULL,
          vault_key varbinary(max) NOT NULL,
          key_generation int NOT NULL,
          must_change_password bit NOT NULL DEFAULT 0,
          created_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET(),
          created_by nvarchar(128) NOT NULL DEFAULT USER_NAME(),
          updated_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET(),
          rv rowversion NOT NULL,
          CONSTRAINT ck_users_login CHECK (LEN(login) BETWEEN 2 AND 63
            AND login COLLATE Latin1_General_BIN LIKE N'[a-z]%'
            AND login COLLATE Latin1_General_BIN NOT LIKE N'%[^a-z0-9._-]%'));

        CREATE TABLE itdesk.folders(
          id uniqueidentifier NOT NULL CONSTRAINT pk_folders PRIMARY KEY,
          parent_id uniqueidentifier NULL,
          version bigint NOT NULL,
          updated_at datetimeoffset NOT NULL,
          deleted bit NOT NULL DEFAULT 0,
          data varbinary(max) NOT NULL,
          rv rowversion NOT NULL);
        CREATE INDEX ix_folders_parent ON itdesk.folders(parent_id);
        CREATE INDEX ix_folders_rv ON itdesk.folders(rv);

        CREATE TABLE itdesk.entries(
          id uniqueidentifier NOT NULL CONSTRAINT pk_entries PRIMARY KEY,
          folder_id uniqueidentifier NULL,
          version bigint NOT NULL,
          updated_at datetimeoffset NOT NULL,
          deleted bit NOT NULL DEFAULT 0,
          data varbinary(max) NOT NULL,
          secret varbinary(max) NULL,
          otp varbinary(max) NULL,
          rv rowversion NOT NULL);
        CREATE INDEX ix_entries_folder ON itdesk.entries(folder_id);
        CREATE INDEX ix_entries_rv ON itdesk.entries(rv);

        CREATE TABLE itdesk.objects(
          id uniqueidentifier NOT NULL CONSTRAINT pk_objects PRIMARY KEY,
          kind nvarchar(32) NOT NULL,
          version bigint NOT NULL,
          updated_at datetimeoffset NOT NULL,
          deleted bit NOT NULL DEFAULT 0,
          data varbinary(max) NOT NULL,
          secret varbinary(max) NULL,
          rv rowversion NOT NULL);
        CREATE INDEX ix_objects_kind ON itdesk.objects(kind);
        CREATE INDEX ix_objects_rv ON itdesk.objects(rv);

        CREATE TABLE itdesk.audit(
          id bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_audit PRIMARY KEY,
          at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET(),
          login nvarchar(128) NOT NULL DEFAULT USER_NAME(),
          tbl nvarchar(32) NOT NULL,
          item nvarchar(64) NOT NULL,
          op nvarchar(8) NOT NULL,
          version bigint NULL);
        CREATE INDEX ix_audit_at ON itdesk.audit(at);
        GO
        -- Protokoll aller Änderungen.
        CREATE TRIGGER itdesk.trg_folders_audit ON itdesk.folders AFTER INSERT, UPDATE, DELETE AS
        BEGIN
          SET NOCOUNT ON;
          INSERT INTO itdesk.audit(tbl, item, op, version)
          SELECT N'folders', CONVERT(nvarchar(64), COALESCE(i.id, d.id)),
            CASE WHEN i.id IS NULL THEN N'PURGE' WHEN d.id IS NULL THEN N'INSERT'
                 WHEN i.deleted = 1 AND d.deleted = 0 THEN N'DELETE' ELSE N'UPDATE' END,
            COALESCE(i.version, d.version)
          FROM inserted i FULL OUTER JOIN deleted d ON i.id = d.id;
        END
        GO
        CREATE TRIGGER itdesk.trg_entries_audit ON itdesk.entries AFTER INSERT, UPDATE, DELETE AS
        BEGIN
          SET NOCOUNT ON;
          INSERT INTO itdesk.audit(tbl, item, op, version)
          SELECT N'entries', CONVERT(nvarchar(64), COALESCE(i.id, d.id)),
            CASE WHEN i.id IS NULL THEN N'PURGE' WHEN d.id IS NULL THEN N'INSERT'
                 WHEN i.deleted = 1 AND d.deleted = 0 THEN N'DELETE' ELSE N'UPDATE' END,
            COALESCE(i.version, d.version)
          FROM inserted i FULL OUTER JOIN deleted d ON i.id = d.id;
        END
        GO
        CREATE TRIGGER itdesk.trg_objects_audit ON itdesk.objects AFTER INSERT, UPDATE, DELETE AS
        BEGIN
          SET NOCOUNT ON;
          INSERT INTO itdesk.audit(tbl, item, op, version)
          SELECT N'objects', CONVERT(nvarchar(64), COALESCE(i.id, d.id)),
            CASE WHEN i.id IS NULL THEN N'PURGE' WHEN d.id IS NULL THEN N'INSERT'
                 WHEN i.deleted = 1 AND d.deleted = 0 THEN N'DELETE' ELSE N'UPDATE' END,
            COALESCE(i.version, d.version)
          FROM inserted i FULL OUTER JOIN deleted d ON i.id = d.id;
        END
        GO
        CREATE TRIGGER itdesk.trg_users_audit ON itdesk.users AFTER INSERT, UPDATE, DELETE AS
        BEGIN
          SET NOCOUNT ON;
          INSERT INTO itdesk.audit(tbl, item, op)
          SELECT N'users', COALESCE(i.login, d.login),
            CASE WHEN i.login IS NULL THEN N'DELETE' WHEN d.login IS NULL THEN N'INSERT' ELSE N'UPDATE' END
          FROM inserted i FULL OUTER JOIN deleted d ON i.login = d.login;
        END
        GO
        -- Versionssperre: Clients melden nach dem Verbinden ihren Schema-Stand (SESSION_CONTEXT itdesk.client_schema).
        -- Zu alte Programmversionen sehen und ändern dadurch nichts und können die Daten nicht beschädigen.
        CREATE FUNCTION itdesk.fn_client_ok() RETURNS TABLE WITH SCHEMABINDING AS RETURN
          SELECT 1 AS ok FROM itdesk.schema_info s
          WHERE s.id = 1 AND TRY_CAST(SESSION_CONTEXT(N'itdesk.client_schema') AS int) >= s.min_client_schema;
        GO
        -- Benutzer sehen nur ihren eigenen Eintrag (verpackte Schlüssel anderer bleiben verborgen), Admins alle.
        CREATE FUNCTION itdesk.fn_user_visible(@login nvarchar(64)) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          SELECT 1 AS ok FROM itdesk.schema_info s
          WHERE s.id = 1 AND TRY_CAST(SESSION_CONTEXT(N'itdesk.client_schema') AS int) >= s.min_client_schema
            AND (@login = USER_NAME() COLLATE DATABASE_DEFAULT OR IS_MEMBER(N'itdesk_admin') = 1);
        GO
        CREATE SECURITY POLICY itdesk.p_client
          ADD FILTER PREDICATE itdesk.fn_client_ok() ON itdesk.folders,
          ADD BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.folders AFTER INSERT,
          ADD BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.folders AFTER UPDATE,
          ADD FILTER PREDICATE itdesk.fn_client_ok() ON itdesk.entries,
          ADD BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.entries AFTER INSERT,
          ADD BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.entries AFTER UPDATE,
          ADD FILTER PREDICATE itdesk.fn_client_ok() ON itdesk.objects,
          ADD BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.objects AFTER INSERT,
          ADD BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.objects AFTER UPDATE,
          ADD FILTER PREDICATE itdesk.fn_client_ok() ON itdesk.vault,
          ADD BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.vault AFTER INSERT,
          ADD BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.vault AFTER UPDATE,
          ADD FILTER PREDICATE itdesk.fn_user_visible(login) ON itdesk.users,
          ADD BLOCK PREDICATE itdesk.fn_user_visible(login) ON itdesk.users AFTER INSERT,
          ADD BLOCK PREDICATE itdesk.fn_user_visible(login) ON itdesk.users AFTER UPDATE
          WITH (STATE = ON);
        GO
        -- ---- Benutzerverwaltung ------------------------------------------------------------------
        -- Admins brauchen kein ALTER ANY USER: Anlegen/Ändern/Löschen von Konten läuft nur über diese Prozeduren.
        -- Die äußeren Prozeduren prüfen im Kontext des Aufrufers, die inneren (impl_*) laufen als Eigentümer und sind
        -- nur über die Besitzkette erreichbar (keine eigenen Rechte vergeben).

        CREATE PROCEDURE itdesk.impl_check_target @p_login nvarchar(64) WITH EXECUTE AS OWNER AS
        BEGIN
          SET NOCOUNT ON;
          IF @p_login IS NULL OR LEN(@p_login) NOT BETWEEN 2 AND 63
             OR @p_login COLLATE Latin1_General_BIN NOT LIKE N'[a-z]%'
             OR @p_login COLLATE Latin1_General_BIN LIKE N'%[^a-z0-9._-]%'
            THROW 50010, N'Ungültiger Benutzername.', 1;
          IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = @p_login
                     AND (type <> 'S' OR authentication_type <> 2 OR IS_ROLEMEMBER(N'db_owner', name) = 1))
          BEGIN
            DECLARE @m nvarchar(400) = CONCAT(N'Das Konto „', @p_login, N'“ wird nicht von IT-Desk verwaltet.');
            THROW 50011, @m, 1;
          END
        END
        GO
        CREATE PROCEDURE itdesk.impl_create_login @p_login nvarchar(64), @p_password nvarchar(400), @p_role nvarchar(16) WITH EXECUTE AS OWNER AS
        BEGIN
          SET NOCOUNT ON;
          EXEC itdesk.impl_check_target @p_login;
          IF DATABASE_PRINCIPAL_ID(@p_login) IS NOT NULL
          BEGIN
            DECLARE @m nvarchar(400) = CONCAT(N'In der Datenbank gibt es bereits ein Konto „', @p_login, N'“.');
            THROW 50012, @m, 1;
          END
          DECLARE @sql nvarchar(max) = N'CREATE USER ' + QUOTENAME(@p_login) + N' WITH PASSWORD = N''' + REPLACE(@p_password, N'''', N'''''') + N''', DEFAULT_SCHEMA = itdesk';
          EXEC (@sql);
          SET @sql = N'ALTER ROLE ' + QUOTENAME(N'itdesk_' + @p_role) + N' ADD MEMBER ' + QUOTENAME(@p_login);
          EXEC (@sql);
        END
        GO
        CREATE PROCEDURE itdesk.impl_set_role @p_login nvarchar(64), @p_role nvarchar(16) WITH EXECUTE AS OWNER AS
        BEGIN
          SET NOCOUNT ON;
          EXEC itdesk.impl_check_target @p_login;
          DECLARE @sql nvarchar(max);
          DECLARE @g sysname;
          DECLARE roles CURSOR LOCAL FAST_FORWARD FOR
            SELECT r.name FROM sys.database_role_members m
            JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
            JOIN sys.database_principals u ON u.principal_id = m.member_principal_id
            WHERE u.name = @p_login AND r.name IN (N'itdesk_admin', N'itdesk_user', N'itdesk_readonly');
          OPEN roles;
          FETCH NEXT FROM roles INTO @g;
          WHILE @@FETCH_STATUS = 0
          BEGIN
            SET @sql = N'ALTER ROLE ' + QUOTENAME(@g) + N' DROP MEMBER ' + QUOTENAME(@p_login);
            EXEC (@sql);
            FETCH NEXT FROM roles INTO @g;
          END
          CLOSE roles;
          DEALLOCATE roles;
          SET @sql = N'ALTER ROLE ' + QUOTENAME(N'itdesk_' + @p_role) + N' ADD MEMBER ' + QUOTENAME(@p_login);
          EXEC (@sql);
        END
        GO
        CREATE PROCEDURE itdesk.impl_set_password @p_login nvarchar(64), @p_password nvarchar(400) WITH EXECUTE AS OWNER AS
        BEGIN
          SET NOCOUNT ON;
          EXEC itdesk.impl_check_target @p_login;
          DECLARE @sql nvarchar(max) = N'ALTER USER ' + QUOTENAME(@p_login) + N' WITH PASSWORD = N''' + REPLACE(@p_password, N'''', N'''''') + N'''';
          EXEC (@sql);
        END
        GO
        CREATE PROCEDURE itdesk.impl_drop_login @p_login nvarchar(64) WITH EXECUTE AS OWNER AS
        BEGIN
          SET NOCOUNT ON;
          EXEC itdesk.impl_check_target @p_login;
          IF DATABASE_PRINCIPAL_ID(@p_login) IS NOT NULL
          BEGIN
            DECLARE @sql nvarchar(max) = N'DROP USER ' + QUOTENAME(@p_login);
            EXEC (@sql);
          END
        END
        GO
        CREATE PROCEDURE itdesk.check_admin AS
        BEGIN
          SET NOCOUNT ON;
          IF ISNULL(IS_MEMBER(N'itdesk_admin'), 0) = 0
            THROW 50001, N'Nur Administratoren dürfen Benutzer verwalten.', 1;
        END
        GO
        CREATE PROCEDURE itdesk.check_admins_left AS
        BEGIN
          SET NOCOUNT ON;
          IF NOT EXISTS (SELECT 1 FROM itdesk.users WHERE role = N'admin')
            THROW 50002, N'Es muss mindestens ein Administrator bleiben.', 1;
        END
        GO
        CREATE PROCEDURE itdesk.admin_create_login @p_login nvarchar(64), @p_password nvarchar(400), @p_role nvarchar(16) AS
        BEGIN
          SET NOCOUNT ON;
          EXEC itdesk.check_admin;
          IF @p_role NOT IN (N'admin', N'user', N'readonly') THROW 50003, N'Ungültige Rolle.', 1;
          IF NOT EXISTS (SELECT 1 FROM itdesk.users WHERE login = @p_login AND role = @p_role)
            THROW 50004, N'Zuerst den Benutzereintrag anlegen.', 1;
          EXEC itdesk.impl_create_login @p_login, @p_password, @p_role;
        END
        GO
        CREATE PROCEDURE itdesk.admin_set_role @p_login nvarchar(64), @p_role nvarchar(16) AS
        BEGIN
          SET NOCOUNT ON;
          EXEC itdesk.check_admin;
          IF @p_role NOT IN (N'admin', N'user', N'readonly') THROW 50003, N'Ungültige Rolle.', 1;
          UPDATE itdesk.users SET role = @p_role, updated_at = SYSDATETIMEOFFSET() WHERE login = @p_login;
          IF @@ROWCOUNT = 0
          BEGIN
            DECLARE @m nvarchar(400) = CONCAT(N'Unbekannter Benutzer „', @p_login, N'“.');
            THROW 50005, @m, 1;
          END
          EXEC itdesk.check_admins_left;
          EXEC itdesk.impl_set_role @p_login, @p_role;
        END
        GO
        CREATE PROCEDURE itdesk.admin_set_password @p_login nvarchar(64), @p_password nvarchar(400) AS
        BEGIN
          SET NOCOUNT ON;
          EXEC itdesk.check_admin;
          IF NOT EXISTS (SELECT 1 FROM itdesk.users WHERE login = @p_login)
          BEGIN
            DECLARE @m nvarchar(400) = CONCAT(N'Unbekannter Benutzer „', @p_login, N'“.');
            THROW 50005, @m, 1;
          END
          EXEC itdesk.impl_set_password @p_login, @p_password;
        END
        GO
        CREATE PROCEDURE itdesk.admin_drop_login @p_login nvarchar(64) AS
        BEGIN
          SET NOCOUNT ON;
          EXEC itdesk.check_admin;
          IF @p_login = USER_NAME() COLLATE DATABASE_DEFAULT THROW 50006, N'Das eigene Konto kann nicht entfernt werden.', 1;
          DELETE FROM itdesk.users WHERE login = @p_login;
          IF @@ROWCOUNT = 0
          BEGIN
            DECLARE @m nvarchar(400) = CONCAT(N'Unbekannter Benutzer „', @p_login, N'“.');
            THROW 50005, @m, 1;
          END
          EXEC itdesk.check_admins_left;
          EXEC itdesk.impl_drop_login @p_login;
        END
        GO
        -- ---- Rechte ------------------------------------------------------------------------------
        GRANT SELECT ON itdesk.schema_info TO itdesk_readonly;
        GRANT SELECT ON itdesk.migrations TO itdesk_readonly;
        GRANT SELECT ON itdesk.vault TO itdesk_readonly;
        GRANT SELECT ON itdesk.users TO itdesk_readonly;
        GRANT SELECT ON itdesk.folders TO itdesk_readonly;
        GRANT SELECT ON itdesk.entries TO itdesk_readonly;
        GRANT SELECT ON itdesk.objects TO itdesk_readonly;
        GRANT UPDATE (private_key, kdf_salt, kdf_mem, kdf_passes, must_change_password, updated_at) ON itdesk.users TO itdesk_readonly;
        GRANT INSERT, UPDATE ON itdesk.folders TO itdesk_user;
        GRANT INSERT, UPDATE ON itdesk.entries TO itdesk_user;
        GRANT INSERT, UPDATE ON itdesk.objects TO itdesk_user;
        GRANT INSERT, UPDATE, DELETE ON itdesk.users TO itdesk_admin;
        GRANT INSERT, UPDATE, DELETE ON itdesk.vault TO itdesk_admin;
        GRANT DELETE ON itdesk.folders TO itdesk_admin;
        GRANT DELETE ON itdesk.entries TO itdesk_admin;
        GRANT DELETE ON itdesk.objects TO itdesk_admin;
        GRANT SELECT ON itdesk.audit TO itdesk_admin;
        GRANT EXECUTE ON itdesk.admin_create_login TO itdesk_admin;
        GRANT EXECUTE ON itdesk.admin_set_role TO itdesk_admin;
        GRANT EXECUTE ON itdesk.admin_set_password TO itdesk_admin;
        GRANT EXECUTE ON itdesk.admin_drop_login TO itdesk_admin;
        """;

    // ───────────────────────────── Migration 2 ─────────────────────────────
    // Ordner-Berechtigungen (ACL). Ein eingeschränkter Ordner (acl_folders) ist samt allem darunter nur für die eingetragenen
    // Benutzer (acl_members) sichtbar, wahlweise nur lesend; Administratoren sehen immer alles. Ohne Eintrag gelten die Rollen.
    // Durchgesetzt über die Security Policy (Filter- und Block-Prädikate ersetzen die bisherigen von p_client). acl_state.stamp
    // zählt jede Änderung, die die Sichtbarkeit verschieben kann (ACL, Verschieben) – Clients holen dann vollständig neu ab.
    // Ältere Clients kennen das nicht und werden über min_client_schema gesperrt.

    private const string Migration2 = """
        CREATE TABLE itdesk.acl_folders(
          folder_id uniqueidentifier NOT NULL CONSTRAINT pk_acl_folders PRIMARY KEY,
          updated_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET(),
          updated_by nvarchar(128) NOT NULL DEFAULT USER_NAME());

        CREATE TABLE itdesk.acl_members(
          folder_id uniqueidentifier NOT NULL
            CONSTRAINT fk_acl_members_folder REFERENCES itdesk.acl_folders(folder_id) ON DELETE CASCADE,
          login nvarchar(64) NOT NULL
            CONSTRAINT fk_acl_members_user REFERENCES itdesk.users(login) ON DELETE CASCADE,
          can_edit bit NOT NULL DEFAULT 1,
          CONSTRAINT pk_acl_members PRIMARY KEY (folder_id, login));
        CREATE INDEX ix_acl_members_login ON itdesk.acl_members(login);

        -- rowversion: Änderungen bewegen @@DBTS, darauf achten die Clients (Abfrage alle paar Sekunden).
        CREATE TABLE itdesk.acl_state(
          id int NOT NULL CONSTRAINT pk_acl_state PRIMARY KEY DEFAULT 1 CONSTRAINT ck_acl_state_id CHECK (id = 1),
          stamp bigint NOT NULL,
          rv rowversion NOT NULL);
        INSERT INTO itdesk.acl_state(stamp) VALUES (1);

        -- Ordnerstruktur ohne Inhalte und ohne Filter für die Prädikate: Ein Prädikat darf die eigene, gefilterte Tabelle nicht
        -- lesen (SQL Server meldet sonst eine Selbstreferenz). Kein Recht für Benutzer, gepflegt per Trigger.
        CREATE TABLE itdesk.folder_tree(
          id uniqueidentifier NOT NULL CONSTRAINT pk_folder_tree PRIMARY KEY,
          parent_id uniqueidentifier NULL,
          deleted bit NOT NULL);
        CREATE INDEX ix_folder_tree_parent ON itdesk.folder_tree(parent_id);

        -- Protokolleinträge für Berechtigungen nennen Ordner und Benutzer.
        ALTER TABLE itdesk.audit ALTER COLUMN item nvarchar(200) NOT NULL;
        GO
        ALTER SECURITY POLICY itdesk.p_client WITH (STATE = OFF);
        INSERT INTO itdesk.folder_tree(id, parent_id, deleted) SELECT id, parent_id, deleted FROM itdesk.folders;
        ALTER SECURITY POLICY itdesk.p_client WITH (STATE = ON);
        GO
        CREATE TRIGGER itdesk.trg_folders_tree ON itdesk.folders AFTER INSERT, UPDATE, DELETE AS
        BEGIN
          SET NOCOUNT ON;
          DELETE t FROM itdesk.folder_tree t JOIN deleted d ON d.id = t.id WHERE NOT EXISTS (SELECT 1 FROM inserted i WHERE i.id = d.id);
          UPDATE t SET parent_id = i.parent_id, deleted = i.deleted FROM itdesk.folder_tree t JOIN inserted i ON i.id = t.id;
          INSERT INTO itdesk.folder_tree(id, parent_id, deleted)
          SELECT i.id, i.parent_id, i.deleted FROM inserted i WHERE NOT EXISTS (SELECT 1 FROM itdesk.folder_tree t WHERE t.id = i.id);
        END
        GO
        -- Ordner (samt Unterordnern), die der angemeldete Benutzer nicht sehen (@write = 0) bzw. nicht ändern (@write = 1)
        -- darf (Baum aus folder_tree). Für Administratoren leer.
        CREATE FUNCTION itdesk.fn_acl_denied(@write bit) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          WITH d(id, depth) AS (
            SELECT a.folder_id, 0 FROM itdesk.acl_folders a
            WHERE ISNULL(IS_MEMBER(N'itdesk_admin'), 0) = 0 AND ISNULL(IS_MEMBER(N'db_owner'), 0) = 0
              AND NOT EXISTS (SELECT 1 FROM itdesk.acl_members m
                WHERE m.folder_id = a.folder_id AND m.login = USER_NAME() COLLATE DATABASE_DEFAULT AND (m.can_edit = 1 OR @write = 0))
            UNION ALL
            SELECT f.id, d.depth + 1 FROM itdesk.folder_tree f JOIN d ON f.parent_id = d.id WHERE d.depth < 90)
          SELECT DISTINCT id FROM d;
        GO
        -- Ordner löschen nur, wenn darunter nichts liegt, was der Benutzer nicht ändern darf (sonst bliebe es verwaist zurück).
        CREATE FUNCTION itdesk.fn_acl_delete_blocked(@id uniqueidentifier) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          WITH sub(id, depth) AS (
            SELECT f.id, 1 FROM itdesk.folder_tree f WHERE f.parent_id = @id
            UNION ALL
            SELECT f.id, s.depth + 1 FROM itdesk.folder_tree f JOIN sub s ON f.parent_id = s.id WHERE s.depth < 90)
          SELECT 1 AS blocked FROM sub JOIN itdesk.folder_tree f ON f.id = sub.id
          WHERE f.deleted = 0 AND EXISTS (SELECT 1 FROM itdesk.fn_acl_denied(1) d WHERE d.id = sub.id);
        GO
        CREATE FUNCTION itdesk.fn_folder_read(@id uniqueidentifier) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          SELECT 1 AS ok FROM itdesk.schema_info s
          WHERE s.id = 1 AND TRY_CAST(SESSION_CONTEXT(N'itdesk.client_schema') AS int) >= s.min_client_schema
            AND NOT EXISTS (SELECT 1 FROM itdesk.fn_acl_denied(0) d WHERE d.id = @id);
        GO
        CREATE FUNCTION itdesk.fn_folder_change(@id uniqueidentifier) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          SELECT 1 AS ok FROM itdesk.schema_info s
          WHERE s.id = 1 AND TRY_CAST(SESSION_CONTEXT(N'itdesk.client_schema') AS int) >= s.min_client_schema
            AND NOT EXISTS (SELECT 1 FROM itdesk.fn_acl_denied(1) d WHERE d.id = @id);
        GO
        CREATE FUNCTION itdesk.fn_folder_write(@id uniqueidentifier, @parent uniqueidentifier, @deleted bit) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          SELECT 1 AS ok FROM itdesk.schema_info s
          WHERE s.id = 1 AND TRY_CAST(SESSION_CONTEXT(N'itdesk.client_schema') AS int) >= s.min_client_schema
            AND NOT EXISTS (SELECT 1 FROM itdesk.fn_acl_denied(1) d WHERE d.id = @id OR d.id = @parent)
            AND (@deleted = 0 OR NOT EXISTS (SELECT 1 FROM itdesk.fn_acl_delete_blocked(@id)));
        GO
        CREATE FUNCTION itdesk.fn_entry_read(@folder uniqueidentifier) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          SELECT 1 AS ok FROM itdesk.schema_info s
          WHERE s.id = 1 AND TRY_CAST(SESSION_CONTEXT(N'itdesk.client_schema') AS int) >= s.min_client_schema
            AND (@folder IS NULL OR NOT EXISTS (SELECT 1 FROM itdesk.fn_acl_denied(0) d WHERE d.id = @folder));
        GO
        CREATE FUNCTION itdesk.fn_entry_write(@folder uniqueidentifier) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          SELECT 1 AS ok FROM itdesk.schema_info s
          WHERE s.id = 1 AND TRY_CAST(SESSION_CONTEXT(N'itdesk.client_schema') AS int) >= s.min_client_schema
            AND (@folder IS NULL OR NOT EXISTS (SELECT 1 FROM itdesk.fn_acl_denied(1) d WHERE d.id = @folder));
        GO
        ALTER SECURITY POLICY itdesk.p_client
          ALTER FILTER PREDICATE itdesk.fn_folder_read(id) ON itdesk.folders,
          ALTER BLOCK PREDICATE itdesk.fn_folder_write(id, parent_id, deleted) ON itdesk.folders AFTER INSERT,
          ALTER BLOCK PREDICATE itdesk.fn_folder_write(id, parent_id, deleted) ON itdesk.folders AFTER UPDATE,
          ADD BLOCK PREDICATE itdesk.fn_folder_change(id) ON itdesk.folders BEFORE UPDATE,
          ADD BLOCK PREDICATE itdesk.fn_folder_change(id) ON itdesk.folders BEFORE DELETE,
          ALTER FILTER PREDICATE itdesk.fn_entry_read(folder_id) ON itdesk.entries,
          ALTER BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.entries AFTER INSERT,
          ALTER BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.entries AFTER UPDATE,
          ADD BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.entries BEFORE UPDATE,
          ADD BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.entries BEFORE DELETE;
        GO
        CREATE TRIGGER itdesk.trg_acl_folders_audit ON itdesk.acl_folders AFTER INSERT, UPDATE, DELETE AS
        BEGIN
          SET NOCOUNT ON;
          UPDATE itdesk.acl_state SET stamp = stamp + 1 WHERE id = 1;
          INSERT INTO itdesk.audit(tbl, item, op)
          SELECT N'acl_folders', CONVERT(nvarchar(64), COALESCE(i.folder_id, d.folder_id)),
            CASE WHEN i.folder_id IS NULL THEN N'DELETE' WHEN d.folder_id IS NULL THEN N'INSERT' ELSE N'UPDATE' END
          FROM inserted i FULL OUTER JOIN deleted d ON i.folder_id = d.folder_id;
        END
        GO
        CREATE TRIGGER itdesk.trg_acl_members_audit ON itdesk.acl_members AFTER INSERT, UPDATE, DELETE AS
        BEGIN
          SET NOCOUNT ON;
          UPDATE itdesk.acl_state SET stamp = stamp + 1 WHERE id = 1;
          INSERT INTO itdesk.audit(tbl, item, op)
          SELECT N'acl_members', CONCAT(CONVERT(nvarchar(64), COALESCE(i.folder_id, d.folder_id)), N' ', COALESCE(i.login, d.login)),
            CASE WHEN i.folder_id IS NULL THEN N'DELETE' WHEN d.folder_id IS NULL THEN N'INSERT' ELSE N'UPDATE' END
          FROM inserted i FULL OUTER JOIN deleted d ON i.folder_id = d.folder_id AND i.login = d.login;
        END
        GO
        CREATE TRIGGER itdesk.trg_folders_move ON itdesk.folders AFTER UPDATE AS
        BEGIN
          SET NOCOUNT ON;
          IF UPDATE(parent_id) AND EXISTS (SELECT 1 FROM itdesk.acl_folders) AND EXISTS (
              SELECT 1 FROM inserted i JOIN deleted d ON d.id = i.id
              WHERE i.parent_id <> d.parent_id OR (i.parent_id IS NULL AND d.parent_id IS NOT NULL) OR (i.parent_id IS NOT NULL AND d.parent_id IS NULL))
            UPDATE itdesk.acl_state SET stamp = stamp + 1 WHERE id = 1;
        END
        GO
        CREATE TRIGGER itdesk.trg_entries_move ON itdesk.entries AFTER UPDATE AS
        BEGIN
          SET NOCOUNT ON;
          IF UPDATE(folder_id) AND EXISTS (SELECT 1 FROM itdesk.acl_folders) AND EXISTS (
              SELECT 1 FROM inserted i JOIN deleted d ON d.id = i.id
              WHERE i.folder_id <> d.folder_id OR (i.folder_id IS NULL AND d.folder_id IS NOT NULL) OR (i.folder_id IS NOT NULL AND d.folder_id IS NULL))
            UPDATE itdesk.acl_state SET stamp = stamp + 1 WHERE id = 1;
        END
        GO
        GRANT SELECT ON itdesk.acl_state TO itdesk_readonly;
        GRANT SELECT ON itdesk.fn_acl_denied TO itdesk_readonly;
        GRANT SELECT, INSERT, UPDATE, DELETE ON itdesk.acl_folders TO itdesk_admin;
        GRANT SELECT, INSERT, UPDATE, DELETE ON itdesk.acl_members TO itdesk_admin;
        -- Clients vor Schema-Stand 2 kennen die Berechtigungen nicht (lokale Kopie würde verborgene Ordner behalten).
        UPDATE itdesk.schema_info SET min_client_schema = 2 WHERE id = 1;
        """;

    // ───────────────────────────── Migration 3 ─────────────────────────────
    // Manipulationssicheres Protokoll (wie PostgreSQL-Migration 4): laufende Nummer (seq) und SHA-256-Kette (hash).
    // Inhalt als UTF-16 (nvarchar), Längenangaben in Byte – siehe AuditChain.Canonical, muss exakt übereinstimmen.

    private const string Migration3 = """
        ALTER TABLE itdesk.audit ADD seq bigint NULL, hash varbinary(32) NULL;
        GO
        CREATE FUNCTION itdesk.fn_audit_canon(@seq bigint, @at datetimeoffset, @login nvarchar(128), @tbl nvarchar(32),
          @item nvarchar(200), @op nvarchar(8), @version bigint) RETURNS varbinary(max) AS
        BEGIN
          RETURN CAST(CONCAT(N'itdesk-audit-v1', NCHAR(10), CONVERT(nvarchar(20), @seq),
            NCHAR(10), CONVERT(nvarchar(20), DATEDIFF_BIG(microsecond, CONVERT(datetimeoffset, '1970-01-01T00:00:00+00:00'), @at)),
            NCHAR(10), CONVERT(nvarchar(20), DATALENGTH(@login)), N':', @login,
            NCHAR(10), CONVERT(nvarchar(20), DATALENGTH(@tbl)), N':', @tbl,
            NCHAR(10), CONVERT(nvarchar(20), DATALENGTH(@item)), N':', @item,
            NCHAR(10), CONVERT(nvarchar(20), DATALENGTH(@op)), N':', @op,
            NCHAR(10), ISNULL(CONVERT(nvarchar(20), @version), N'')) AS varbinary(max));
        END
        GO
        -- Bestehende Zeilen in der Reihenfolge ihrer Entstehung verketten.
        DECLARE @n bigint = 0, @h varbinary(32) = CONVERT(varbinary(32), REPLICATE(CHAR(0), 32));
        DECLARE @id bigint, @at datetimeoffset, @login nvarchar(128), @tbl nvarchar(32), @item nvarchar(200), @op nvarchar(8), @version bigint;
        DECLARE c CURSOR LOCAL FAST_FORWARD FOR
          SELECT id, at, login, tbl, item, op, version FROM itdesk.audit WITH (TABLOCKX, HOLDLOCK) ORDER BY id;
        OPEN c;
        FETCH NEXT FROM c INTO @id, @at, @login, @tbl, @item, @op, @version;
        WHILE @@FETCH_STATUS = 0
        BEGIN
          SET @n += 1;
          SET @h = HASHBYTES('SHA2_256', @h + itdesk.fn_audit_canon(@n, @at, @login, @tbl, @item, @op, @version));
          UPDATE itdesk.audit SET seq = @n, hash = @h WHERE id = @id;
          FETCH NEXT FROM c INTO @id, @at, @login, @tbl, @item, @op, @version;
        END
        CLOSE c;
        DEALLOCATE c;
        GO
        CREATE UNIQUE INDEX ux_audit_seq ON itdesk.audit(seq) WHERE seq IS NOT NULL;
        GO
        CREATE TRIGGER itdesk.trg_audit_chain ON itdesk.audit AFTER INSERT AS
        BEGIN
          SET NOCOUNT ON;
          DECLARE @r int;
          EXEC @r = sp_getapplock @Resource = N'itdesk_audit', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 30000;
          IF @r < 0 THROW 50001, N'Das Protokoll ist gerade gesperrt. Bitte noch einmal versuchen.', 1;
          DECLARE @seq bigint, @prev varbinary(32);
          SELECT TOP (1) @seq = seq, @prev = hash FROM itdesk.audit WITH (UPDLOCK) WHERE seq IS NOT NULL ORDER BY seq DESC;
          SET @seq = ISNULL(@seq, 0);
          SET @prev = ISNULL(@prev, CONVERT(varbinary(32), REPLICATE(CHAR(0), 32)));
          DECLARE @id bigint, @at datetimeoffset, @login nvarchar(128), @tbl nvarchar(32), @item nvarchar(200), @op nvarchar(8), @version bigint;
          DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT id, at, login, tbl, item, op, version FROM inserted ORDER BY id;
          OPEN c;
          FETCH NEXT FROM c INTO @id, @at, @login, @tbl, @item, @op, @version;
          WHILE @@FETCH_STATUS = 0
          BEGIN
            SET @seq += 1;
            SET @prev = HASHBYTES('SHA2_256', @prev + itdesk.fn_audit_canon(@seq, @at, @login, @tbl, @item, @op, @version));
            UPDATE itdesk.audit SET seq = @seq, hash = @prev WHERE id = @id;
            FETCH NEXT FROM c INTO @id, @at, @login, @tbl, @item, @op, @version;
          END
          CLOSE c;
          DEALLOCATE c;
        END
        """;

    // ───────────────────────────── Migration 4 ─────────────────────────────
    // Wie PostgreSQL-Migration 5 (ersetzt die unveröffentlichte erste Fassung): Administrator-Log, von Administratoren
    // unterschriebene Schlüsselkette, persönlicher Signaturschlüssel und Bestätigung der öffentlichen Benutzerschlüssel
    // (users.key_proof, key_proof_by) sowie optionale Ordnerbindung für Objekte (SSH-Schlüsselbibliothek), durchgesetzt mit
    // denselben Prädikaten wie bei Sitzungen.

    private const string Migration4 = """
        CREATE TABLE itdesk.admin_log(
          seq int NOT NULL CONSTRAINT pk_admin_log PRIMARY KEY CONSTRAINT ck_admin_log_seq CHECK (seq >= 1),
          action nvarchar(8) NOT NULL CONSTRAINT ck_admin_log_action CHECK (action IN (N'add', N'remove')),
          login nvarchar(64) NOT NULL,
          signing_key varbinary(32) NULL CONSTRAINT ck_admin_log_key CHECK (DATALENGTH(signing_key) = 32),
          prev_hash varbinary(32) NOT NULL CONSTRAINT ck_admin_log_prev CHECK (DATALENGTH(prev_hash) = 32),
          signer nvarchar(64) NOT NULL,
          signature varbinary(64) NOT NULL CONSTRAINT ck_admin_log_sig CHECK (DATALENGTH(signature) = 64),
          created_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET(),
          created_by nvarchar(128) NOT NULL DEFAULT USER_NAME(),
          CONSTRAINT ck_admin_log_add CHECK ((action = N'add' AND signing_key IS NOT NULL) OR (action = N'remove' AND signing_key IS NULL)));
        CREATE TABLE itdesk.key_chain(
          generation int NOT NULL CONSTRAINT pk_key_chain PRIMARY KEY,
          commitment varbinary(32) NOT NULL CONSTRAINT ck_key_chain_commit CHECK (DATALENGTH(commitment) = 32),
          admin_seq int NOT NULL,
          signer nvarchar(64) NOT NULL,
          signature varbinary(64) NOT NULL CONSTRAINT ck_key_chain_sig CHECK (DATALENGTH(signature) = 64),
          created_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET(),
          created_by nvarchar(128) NOT NULL DEFAULT USER_NAME());

        ALTER TABLE itdesk.users ADD
          signing_key varbinary(32) NULL CONSTRAINT ck_users_signing_key CHECK (DATALENGTH(signing_key) = 32),
          signing_private varbinary(max) NULL,
          key_proof varbinary(max) NULL,
          key_proof_by nvarchar(64) NULL;
        ALTER TABLE itdesk.objects ADD folder_id uniqueidentifier NULL;
        GO
        CREATE INDEX ix_objects_folder ON itdesk.objects(folder_id);
        GO
        ALTER SECURITY POLICY itdesk.p_client
          ADD FILTER PREDICATE itdesk.fn_client_ok() ON itdesk.admin_log,
          ADD BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.admin_log AFTER INSERT,
          ADD FILTER PREDICATE itdesk.fn_client_ok() ON itdesk.key_chain,
          ADD BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.key_chain AFTER INSERT,
          ALTER FILTER PREDICATE itdesk.fn_entry_read(folder_id) ON itdesk.objects,
          ALTER BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.objects AFTER INSERT,
          ALTER BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.objects AFTER UPDATE,
          ADD BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.objects BEFORE UPDATE,
          ADD BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.objects BEFORE DELETE;
        GO
        CREATE TRIGGER itdesk.trg_objects_move ON itdesk.objects AFTER UPDATE AS
        BEGIN
          SET NOCOUNT ON;
          IF UPDATE(folder_id) AND EXISTS (SELECT 1 FROM itdesk.acl_folders) AND EXISTS (
              SELECT 1 FROM inserted i JOIN deleted d ON d.id = i.id
              WHERE i.folder_id <> d.folder_id OR (i.folder_id IS NULL AND d.folder_id IS NOT NULL) OR (i.folder_id IS NOT NULL AND d.folder_id IS NULL))
            UPDATE itdesk.acl_state SET stamp = stamp + 1 WHERE id = 1;
        END
        GO
        -- Den eigenen Signaturschlüssel setzt ein Benutzer nur einmal; ändern oder löschen dürfen ihn nur Administratoren
        -- (Passwort zurücksetzen). Schützt vor Versehen; gegen den Datenbankbetreiber hilft der Fingerabdruck-Vergleich.
        CREATE TRIGGER itdesk.trg_users_signing ON itdesk.users AFTER UPDATE AS
        BEGIN
          SET NOCOUNT ON;
          IF UPDATE(signing_key) AND ISNULL(IS_MEMBER(N'itdesk_admin'), 0) = 0 AND EXISTS (
              SELECT 1 FROM inserted i JOIN deleted d ON d.login = i.login
              WHERE d.signing_key IS NOT NULL AND (i.signing_key IS NULL OR i.signing_key <> d.signing_key))
            THROW 50030, N'Der Signaturschlüssel kann nur von einem Administrator geändert werden.', 1;
        END
        GO
        GRANT SELECT ON itdesk.admin_log TO itdesk_readonly;
        GRANT SELECT ON itdesk.key_chain TO itdesk_readonly;
        GRANT INSERT ON itdesk.admin_log TO itdesk_admin;
        GRANT INSERT ON itdesk.key_chain TO itdesk_admin;
        GRANT UPDATE (signing_key, signing_private) ON itdesk.users TO itdesk_readonly;
        -- Ältere Clients prüfen die Schlüsselkette nicht und kennen die Ordnerbindung nicht.
        UPDATE itdesk.schema_info SET min_client_schema = 3 WHERE id = 1;
        """;

    // ───────────────────────────── Migration 5 ─────────────────────────────
    // Wie PostgreSQL-Migration 6: quantensichere Hybridverfahren (ML-KEM-768-Schlüssel der Benutzer, hybride Signaturschlüssel
    // und Signaturen, Aktion 'rekey' im Administrator-Log, Merkmale in der Schlüsselkette). Ältere Clients sperren.

    private const string Migration5 = """
        ALTER TABLE itdesk.admin_log DROP CONSTRAINT ck_admin_log_action, ck_admin_log_key, ck_admin_log_sig, ck_admin_log_add;
        ALTER TABLE itdesk.admin_log ALTER COLUMN signing_key varbinary(2048) NULL;
        ALTER TABLE itdesk.admin_log ALTER COLUMN signature varbinary(4096) NOT NULL;
        ALTER TABLE itdesk.key_chain DROP CONSTRAINT ck_key_chain_sig;
        ALTER TABLE itdesk.key_chain ALTER COLUMN signature varbinary(4096) NOT NULL;
        ALTER TABLE itdesk.key_chain ADD flags int NOT NULL CONSTRAINT df_key_chain_flags DEFAULT 0;
        ALTER TABLE itdesk.users DROP CONSTRAINT ck_users_signing_key;
        ALTER TABLE itdesk.users ALTER COLUMN signing_key varbinary(2048) NULL;
        ALTER TABLE itdesk.users ADD
          kem_key varbinary(2048) NULL,
          kem_private varbinary(max) NULL,
          kem_attest varbinary(64) NULL;
        GO
        ALTER TABLE itdesk.admin_log ADD
          CONSTRAINT ck_admin_log_action CHECK (action IN (N'add', N'remove', N'rekey')),
          CONSTRAINT ck_admin_log_key CHECK (DATALENGTH(signing_key) IN (32, 1985)),
          CONSTRAINT ck_admin_log_sig CHECK (DATALENGTH(signature) IN (64, 3374)),
          CONSTRAINT ck_admin_log_add CHECK ((action IN (N'add', N'rekey') AND signing_key IS NOT NULL) OR (action = N'remove' AND signing_key IS NULL));
        ALTER TABLE itdesk.key_chain ADD CONSTRAINT ck_key_chain_sig CHECK (DATALENGTH(signature) IN (64, 3374));
        ALTER TABLE itdesk.users ADD
          CONSTRAINT ck_users_signing_key CHECK (DATALENGTH(signing_key) IN (32, 1985)),
          CONSTRAINT ck_users_kem_key CHECK (DATALENGTH(kem_key) = 1184);
        GO
        -- Signatur- und ML-KEM-Schlüssel setzt ein Benutzer nur einmal; ändern dürfen ihn nur Administratoren. Ausnahme: Wechsel
        -- vom klassischen auf den hybriden Signaturschlüssel mit gleichem Ed25519-Teil.
        CREATE OR ALTER TRIGGER itdesk.trg_users_signing ON itdesk.users AFTER UPDATE AS
        BEGIN
          SET NOCOUNT ON;
          IF (UPDATE(signing_key) OR UPDATE(kem_key)) AND ISNULL(IS_MEMBER(N'itdesk_admin'), 0) = 0 AND EXISTS (
              SELECT 1 FROM inserted i JOIN deleted d ON d.login = i.login
              WHERE (d.signing_key IS NOT NULL AND (i.signing_key IS NULL OR (i.signing_key <> d.signing_key
                       AND NOT (DATALENGTH(d.signing_key) = 32 AND DATALENGTH(i.signing_key) = 1985
                                AND SUBSTRING(i.signing_key, 1, 1) = 0x02 AND SUBSTRING(i.signing_key, 2, 32) = d.signing_key))))
                 OR (d.kem_key IS NOT NULL AND (i.kem_key IS NULL OR i.kem_key <> d.kem_key)))
            THROW 50030, N'Der Signaturschlüssel kann nur von einem Administrator geändert werden.', 1;
        END
        GO
        GRANT UPDATE (kem_key, kem_private, kem_attest) ON itdesk.users TO itdesk_readonly;
        UPDATE itdesk.schema_info SET min_client_schema = 5 WHERE id = 1;
        """;

    // ───────────────────────────── Migration 6 ─────────────────────────────
    // Verbindungsprotokoll (siehe PgSchema, Migration 7). Ohne EXECUTE AS: Über die Besitzverkettung darf die Prozedur in
    // itdesk.audit schreiben, USER_NAME() bleibt der Aufrufer, und die Ordnerberechtigungen (Security Policy) gelten weiter.

    private const string Migration6 = """
        CREATE PROCEDURE itdesk.log_connect @p_item uniqueidentifier AS
        BEGIN
          SET NOCOUNT ON;
          IF NOT EXISTS (SELECT 1 FROM itdesk.fn_client_ok())
            THROW 50040, N'Diese IT-Desk-Version ist zu alt für die Datenbank.', 1;
          IF EXISTS (SELECT 1 FROM itdesk.entries WHERE id = @p_item AND deleted = 0)
            INSERT INTO itdesk.audit(tbl, item, op) VALUES (N'connections', CONVERT(nvarchar(64), @p_item), N'CONNECT');
        END
        GO
        GRANT EXECUTE ON itdesk.log_connect TO itdesk_readonly;
        """;

    // ───────────────────────────── Migration 7 ─────────────────────────────
    // Gruppen für Ordnerberechtigungen (siehe PgSchema, Migration 8). fn_acl_denied ist schemagebunden und wird von den
    // Prädikatfunktionen benutzt; SQL Server erlaubt dann kein ALTER. Deshalb in derselben Transaktion: Prädikate vorübergehend
    // auf fn_client_ok umstellen, die Funktionskette neu anlegen (jetzt mit Gruppen) und die Prädikate wiederherstellen.

    private const string Migration7 = """
        CREATE TABLE itdesk.groups(
          id uniqueidentifier NOT NULL CONSTRAINT pk_groups PRIMARY KEY,
          name varbinary(max) NOT NULL,
          updated_at datetimeoffset NOT NULL CONSTRAINT df_groups_at DEFAULT SYSDATETIMEOFFSET(),
          updated_by nvarchar(128) NOT NULL CONSTRAINT df_groups_by DEFAULT USER_NAME());

        CREATE TABLE itdesk.group_members(
          group_id uniqueidentifier NOT NULL
            CONSTRAINT fk_group_members_group REFERENCES itdesk.groups(id) ON DELETE CASCADE,
          login nvarchar(64) NOT NULL
            CONSTRAINT fk_group_members_user REFERENCES itdesk.users(login) ON DELETE CASCADE,
          CONSTRAINT pk_group_members PRIMARY KEY (group_id, login));
        CREATE INDEX ix_group_members_login ON itdesk.group_members(login);

        CREATE TABLE itdesk.acl_groups(
          folder_id uniqueidentifier NOT NULL
            CONSTRAINT fk_acl_groups_folder REFERENCES itdesk.acl_folders(folder_id) ON DELETE CASCADE,
          group_id uniqueidentifier NOT NULL
            CONSTRAINT fk_acl_groups_group REFERENCES itdesk.groups(id) ON DELETE CASCADE,
          can_edit bit NOT NULL CONSTRAINT df_acl_groups_edit DEFAULT 1,
          CONSTRAINT pk_acl_groups PRIMARY KEY (folder_id, group_id));
        CREATE INDEX ix_acl_groups_group ON itdesk.acl_groups(group_id);
        GO
        ALTER SECURITY POLICY itdesk.p_client
          ALTER FILTER PREDICATE itdesk.fn_client_ok() ON itdesk.folders,
          ALTER BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.folders AFTER INSERT,
          ALTER BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.folders AFTER UPDATE,
          DROP BLOCK PREDICATE ON itdesk.folders BEFORE UPDATE,
          DROP BLOCK PREDICATE ON itdesk.folders BEFORE DELETE,
          ALTER FILTER PREDICATE itdesk.fn_client_ok() ON itdesk.entries,
          ALTER BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.entries AFTER INSERT,
          ALTER BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.entries AFTER UPDATE,
          DROP BLOCK PREDICATE ON itdesk.entries BEFORE UPDATE,
          DROP BLOCK PREDICATE ON itdesk.entries BEFORE DELETE,
          ALTER FILTER PREDICATE itdesk.fn_client_ok() ON itdesk.objects,
          ALTER BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.objects AFTER INSERT,
          ALTER BLOCK PREDICATE itdesk.fn_client_ok() ON itdesk.objects AFTER UPDATE,
          DROP BLOCK PREDICATE ON itdesk.objects BEFORE UPDATE,
          DROP BLOCK PREDICATE ON itdesk.objects BEFORE DELETE;
        GO
        DROP FUNCTION itdesk.fn_folder_read;
        DROP FUNCTION itdesk.fn_folder_change;
        DROP FUNCTION itdesk.fn_folder_write;
        DROP FUNCTION itdesk.fn_entry_read;
        DROP FUNCTION itdesk.fn_entry_write;
        DROP FUNCTION itdesk.fn_acl_delete_blocked;
        DROP FUNCTION itdesk.fn_acl_denied;
        GO
        -- Wie Migration 2, zusätzlich Freigaben über Gruppen.
        CREATE FUNCTION itdesk.fn_acl_denied(@write bit) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          WITH d(id, depth) AS (
            SELECT a.folder_id, 0 FROM itdesk.acl_folders a
            WHERE ISNULL(IS_MEMBER(N'itdesk_admin'), 0) = 0 AND ISNULL(IS_MEMBER(N'db_owner'), 0) = 0
              AND NOT EXISTS (SELECT 1 FROM itdesk.acl_members m
                WHERE m.folder_id = a.folder_id AND m.login = USER_NAME() COLLATE DATABASE_DEFAULT AND (m.can_edit = 1 OR @write = 0))
              AND NOT EXISTS (SELECT 1 FROM itdesk.acl_groups g JOIN itdesk.group_members gm ON gm.group_id = g.group_id
                WHERE g.folder_id = a.folder_id AND gm.login = USER_NAME() COLLATE DATABASE_DEFAULT AND (g.can_edit = 1 OR @write = 0))
            UNION ALL
            SELECT f.id, d.depth + 1 FROM itdesk.folder_tree f JOIN d ON f.parent_id = d.id WHERE d.depth < 90)
          SELECT DISTINCT id FROM d;
        GO
        CREATE FUNCTION itdesk.fn_acl_delete_blocked(@id uniqueidentifier) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          WITH sub(id, depth) AS (
            SELECT f.id, 1 FROM itdesk.folder_tree f WHERE f.parent_id = @id
            UNION ALL
            SELECT f.id, s.depth + 1 FROM itdesk.folder_tree f JOIN sub s ON f.parent_id = s.id WHERE s.depth < 90)
          SELECT 1 AS blocked FROM sub JOIN itdesk.folder_tree f ON f.id = sub.id
          WHERE f.deleted = 0 AND EXISTS (SELECT 1 FROM itdesk.fn_acl_denied(1) d WHERE d.id = sub.id);
        GO
        CREATE FUNCTION itdesk.fn_folder_read(@id uniqueidentifier) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          SELECT 1 AS ok FROM itdesk.schema_info s
          WHERE s.id = 1 AND TRY_CAST(SESSION_CONTEXT(N'itdesk.client_schema') AS int) >= s.min_client_schema
            AND NOT EXISTS (SELECT 1 FROM itdesk.fn_acl_denied(0) d WHERE d.id = @id);
        GO
        CREATE FUNCTION itdesk.fn_folder_change(@id uniqueidentifier) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          SELECT 1 AS ok FROM itdesk.schema_info s
          WHERE s.id = 1 AND TRY_CAST(SESSION_CONTEXT(N'itdesk.client_schema') AS int) >= s.min_client_schema
            AND NOT EXISTS (SELECT 1 FROM itdesk.fn_acl_denied(1) d WHERE d.id = @id);
        GO
        CREATE FUNCTION itdesk.fn_folder_write(@id uniqueidentifier, @parent uniqueidentifier, @deleted bit) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          SELECT 1 AS ok FROM itdesk.schema_info s
          WHERE s.id = 1 AND TRY_CAST(SESSION_CONTEXT(N'itdesk.client_schema') AS int) >= s.min_client_schema
            AND NOT EXISTS (SELECT 1 FROM itdesk.fn_acl_denied(1) d WHERE d.id = @id OR d.id = @parent)
            AND (@deleted = 0 OR NOT EXISTS (SELECT 1 FROM itdesk.fn_acl_delete_blocked(@id)));
        GO
        CREATE FUNCTION itdesk.fn_entry_read(@folder uniqueidentifier) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          SELECT 1 AS ok FROM itdesk.schema_info s
          WHERE s.id = 1 AND TRY_CAST(SESSION_CONTEXT(N'itdesk.client_schema') AS int) >= s.min_client_schema
            AND (@folder IS NULL OR NOT EXISTS (SELECT 1 FROM itdesk.fn_acl_denied(0) d WHERE d.id = @folder));
        GO
        CREATE FUNCTION itdesk.fn_entry_write(@folder uniqueidentifier) RETURNS TABLE WITH SCHEMABINDING AS RETURN
          SELECT 1 AS ok FROM itdesk.schema_info s
          WHERE s.id = 1 AND TRY_CAST(SESSION_CONTEXT(N'itdesk.client_schema') AS int) >= s.min_client_schema
            AND (@folder IS NULL OR NOT EXISTS (SELECT 1 FROM itdesk.fn_acl_denied(1) d WHERE d.id = @folder));
        GO
        ALTER SECURITY POLICY itdesk.p_client
          ALTER FILTER PREDICATE itdesk.fn_folder_read(id) ON itdesk.folders,
          ALTER BLOCK PREDICATE itdesk.fn_folder_write(id, parent_id, deleted) ON itdesk.folders AFTER INSERT,
          ALTER BLOCK PREDICATE itdesk.fn_folder_write(id, parent_id, deleted) ON itdesk.folders AFTER UPDATE,
          ADD BLOCK PREDICATE itdesk.fn_folder_change(id) ON itdesk.folders BEFORE UPDATE,
          ADD BLOCK PREDICATE itdesk.fn_folder_change(id) ON itdesk.folders BEFORE DELETE,
          ALTER FILTER PREDICATE itdesk.fn_entry_read(folder_id) ON itdesk.entries,
          ALTER BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.entries AFTER INSERT,
          ALTER BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.entries AFTER UPDATE,
          ADD BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.entries BEFORE UPDATE,
          ADD BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.entries BEFORE DELETE,
          ALTER FILTER PREDICATE itdesk.fn_entry_read(folder_id) ON itdesk.objects,
          ALTER BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.objects AFTER INSERT,
          ALTER BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.objects AFTER UPDATE,
          ADD BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.objects BEFORE UPDATE,
          ADD BLOCK PREDICATE itdesk.fn_entry_write(folder_id) ON itdesk.objects BEFORE DELETE;
        GO
        CREATE TRIGGER itdesk.trg_groups_audit ON itdesk.groups AFTER INSERT, UPDATE, DELETE AS
        BEGIN
          SET NOCOUNT ON;
          INSERT INTO itdesk.audit(tbl, item, op)
          SELECT N'groups', CONVERT(nvarchar(64), COALESCE(i.id, d.id)),
            CASE WHEN i.id IS NULL THEN N'DELETE' WHEN d.id IS NULL THEN N'INSERT' ELSE N'UPDATE' END
          FROM inserted i FULL OUTER JOIN deleted d ON i.id = d.id;
        END
        GO
        CREATE TRIGGER itdesk.trg_group_members_audit ON itdesk.group_members AFTER INSERT, UPDATE, DELETE AS
        BEGIN
          SET NOCOUNT ON;
          UPDATE itdesk.acl_state SET stamp = stamp + 1 WHERE id = 1;
          INSERT INTO itdesk.audit(tbl, item, op)
          SELECT N'group_members', CONCAT(CONVERT(nvarchar(64), COALESCE(i.group_id, d.group_id)), N' ', COALESCE(i.login, d.login)),
            CASE WHEN i.group_id IS NULL THEN N'DELETE' WHEN d.group_id IS NULL THEN N'INSERT' ELSE N'UPDATE' END
          FROM inserted i FULL OUTER JOIN deleted d ON i.group_id = d.group_id AND i.login = d.login;
        END
        GO
        CREATE TRIGGER itdesk.trg_acl_groups_audit ON itdesk.acl_groups AFTER INSERT, UPDATE, DELETE AS
        BEGIN
          SET NOCOUNT ON;
          UPDATE itdesk.acl_state SET stamp = stamp + 1 WHERE id = 1;
          INSERT INTO itdesk.audit(tbl, item, op)
          SELECT N'acl_groups', CONCAT(CONVERT(nvarchar(64), COALESCE(i.folder_id, d.folder_id)), N' ', CONVERT(nvarchar(64), COALESCE(i.group_id, d.group_id))),
            CASE WHEN i.folder_id IS NULL THEN N'DELETE' WHEN d.folder_id IS NULL THEN N'INSERT' ELSE N'UPDATE' END
          FROM inserted i FULL OUTER JOIN deleted d ON i.folder_id = d.folder_id AND i.group_id = d.group_id;
        END
        GO
        GRANT SELECT ON itdesk.fn_acl_denied TO itdesk_readonly;
        GRANT SELECT, INSERT, UPDATE, DELETE ON itdesk.groups TO itdesk_admin;
        GRANT SELECT, INSERT, UPDATE, DELETE ON itdesk.group_members TO itdesk_admin;
        GRANT SELECT, INSERT, UPDATE, DELETE ON itdesk.acl_groups TO itdesk_admin;
        """;

    // ───────────────────────────── Migration 8 ─────────────────────────────
    // Richtlinien und Sicherungsprotokoll (siehe PgSchema, Migration 9). Prozeduren ohne EXECUTE AS: Über die Besitzverkettung
    // schreiben sie in itdesk.policy bzw. itdesk.audit, USER_NAME() bleibt der Aufrufer.

    private const string Migration8 = """
        CREATE TABLE itdesk.policy(
          id int NOT NULL PRIMARY KEY CHECK (id = 1),
          max_offline_days int NULL CHECK (max_offline_days IS NULL OR max_offline_days BETWEEN 1 AND 3650),
          updated_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET(),
          updated_by nvarchar(128) NOT NULL DEFAULT USER_NAME());
        INSERT INTO itdesk.policy(id) VALUES (1);
        GRANT SELECT ON itdesk.policy TO itdesk_readonly;
        GO
        CREATE PROCEDURE itdesk.set_offline_policy @p_days int AS
        BEGIN
          SET NOCOUNT ON;
          IF NOT EXISTS (SELECT 1 FROM itdesk.fn_client_ok())
            THROW 50040, N'Diese IT-Desk-Version ist zu alt für die Datenbank.', 1;
          IF ISNULL(IS_MEMBER(N'itdesk_admin'), 0) = 0
            THROW 50041, N'Nur Administratoren dürfen Richtlinien ändern.', 1;
          UPDATE itdesk.policy SET max_offline_days = @p_days, updated_at = SYSDATETIMEOFFSET(), updated_by = USER_NAME() WHERE id = 1;
          INSERT INTO itdesk.audit(tbl, item, op)
          VALUES (N'policy', CONCAT(N'max_offline_days=', ISNULL(CONVERT(nvarchar(16), @p_days), N'unbegrenzt')), N'UPDATE');
        END
        GO
        GRANT EXECUTE ON itdesk.set_offline_policy TO itdesk_admin;
        GO
        CREATE PROCEDURE itdesk.log_backup @p_kind nvarchar(16) AS
        BEGIN
          SET NOCOUNT ON;
          IF NOT EXISTS (SELECT 1 FROM itdesk.fn_client_ok())
            THROW 50040, N'Diese IT-Desk-Version ist zu alt für die Datenbank.', 1;
          IF ISNULL(IS_MEMBER(N'itdesk_admin'), 0) = 0
            THROW 50042, N'Nur Administratoren dürfen Sicherungen ziehen oder einspielen.', 1;
          IF @p_kind NOT IN (N'backup', N'restore')
            THROW 50043, N'Unbekannte Art der Sicherung.', 1;
          INSERT INTO itdesk.audit(tbl, item, op) VALUES (N'backups', @p_kind, N'BACKUP');
        END
        GO
        GRANT EXECUTE ON itdesk.log_backup TO itdesk_admin;
        """;

    // ───────────────────────────── Migration 10 ─────────────────────────────
    // Ausgang einer Sicherung oder eines Einspielens (siehe PgSchema, Migration 11).

    private const string Migration10 = """
        CREATE PROCEDURE itdesk.log_backup_result @p_kind nvarchar(16), @p_ok bit AS
        BEGIN
          SET NOCOUNT ON;
          IF NOT EXISTS (SELECT 1 FROM itdesk.fn_client_ok())
            THROW 50040, N'Diese IT-Desk-Version ist zu alt für die Datenbank.', 1;
          IF ISNULL(IS_MEMBER(N'itdesk_admin'), 0) = 0
            THROW 50042, N'Nur Administratoren dürfen Sicherungen ziehen oder einspielen.', 1;
          IF @p_kind NOT IN (N'backup', N'restore') OR @p_ok IS NULL
            THROW 50043, N'Unbekannte Art der Sicherung.', 1;
          INSERT INTO itdesk.audit(tbl, item, op)
          VALUES (N'backup_results', CONCAT(@p_kind, CASE WHEN @p_ok = 1 THEN N'-ok' ELSE N'-failed' END), N'BACKUP');
        END
        GO
        GRANT EXECUTE ON itdesk.log_backup_result TO itdesk_admin;
        """;

    // ───────────────────────────── Migration 9 ─────────────────────────────
    // Status des Backup-Dienstes (siehe PgSchema, Migration 10). Schreiben nur mit dem Einrichtungskonto (dbo).

    private const string Migration9 = """
        CREATE TABLE itdesk.backup_status(
          id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
          at datetimeoffset NOT NULL,
          job nvarchar(200) NOT NULL CHECK (LEN(job) >= 1),
          ok bit NOT NULL,
          message nvarchar(2000) NOT NULL,
          next_due datetimeoffset NULL);
        GRANT SELECT ON itdesk.backup_status TO itdesk_readonly;
        """;

    // ───────────────────────────── Migration 11 ─────────────────────────────
    // Nur Auftrags-ID und feste Fehlerart statt Klartext, Richtlinie für Passwortmanager (siehe PgSchema, Migration 12).

    private const string Migration11 = """
        DELETE FROM itdesk.backup_status;
        ALTER TABLE itdesk.backup_status DROP COLUMN message;
        ALTER TABLE itdesk.backup_status ADD problem nvarchar(10) NOT NULL CONSTRAINT df_backup_status_problem DEFAULT N''
          CONSTRAINT ck_backup_status_problem CHECK (problem IN (N'', N'dump', N'targets', N'other'));
        ALTER TABLE itdesk.backup_status ADD failed_targets int NOT NULL CONSTRAINT df_backup_status_failed DEFAULT 0
          CONSTRAINT ck_backup_status_failed CHECK (failed_targets BETWEEN 0 AND 100);
        ALTER TABLE itdesk.backup_status ADD CONSTRAINT ck_backup_status_job_id
          CHECK (LEN(job) BETWEEN 1 AND 40 AND job NOT LIKE N'%[^a-z0-9]%' COLLATE Latin1_General_BIN2);
        ALTER TABLE itdesk.policy ADD allow_password_manager bit NOT NULL CONSTRAINT df_policy_password_manager DEFAULT 0;
        GO
        CREATE PROCEDURE itdesk.set_password_manager_policy @p_allow bit AS
        BEGIN
          SET NOCOUNT ON;
          IF NOT EXISTS (SELECT 1 FROM itdesk.fn_client_ok())
            THROW 50040, N'Diese IT-Desk-Version ist zu alt für die Datenbank.', 1;
          IF ISNULL(IS_MEMBER(N'itdesk_admin'), 0) = 0
            THROW 50041, N'Nur Administratoren dürfen Richtlinien ändern.', 1;
          UPDATE itdesk.policy SET allow_password_manager = @p_allow, updated_at = SYSDATETIMEOFFSET(), updated_by = USER_NAME() WHERE id = 1;
          INSERT INTO itdesk.audit(tbl, item, op)
          VALUES (N'policy', CONCAT(N'allow_password_manager=', CONVERT(nvarchar(1), @p_allow)), N'UPDATE');
        END
        GO
        GRANT EXECUTE ON itdesk.set_password_manager_policy TO itdesk_admin;
        """;
}
