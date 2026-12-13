using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace ITDesk.BackupService;

/// <summary>Einmalige Anlage des Sicherungskontos. Das Admin-Konto wird nur dafür benutzt und nie gespeichert.</summary>
public sealed record AccountRequest(DatabaseKind Kind, string Host, int Port, string Database, string AdminUser, string AdminPassword,
    bool TrustServerCertificate, string AccountName = BackupAccount.DefaultName);

/// <summary>Ergebnis der Anlage. <see cref="Password"/> geht nur an die Oberfläche zurück, die es mit dem Auftrag speichert.</summary>
public sealed record AccountResult(bool Ok, string User, string Password, string Message);

public enum CheckLevel { Ok, Warning, Problem }

/// <summary>Ein Prüfpunkt. <see cref="Key"/>: connect, admin, read, report, tool.</summary>
public sealed record CheckItem(string Key, CheckLevel Level, string Text);

public sealed record CheckResult(List<CheckItem> Items)
{
    public bool Ok => Items.TrueForAll(i => i.Level != CheckLevel.Problem);
}

/// <summary>
/// Eigenes Sicherungskonto statt postgres bzw. sa: Es darf sichern und das Ergebnis an IT-Desk melden, aber nichts ändern.
/// <list type="bullet">
/// <item>PostgreSQL: LOGIN, BYPASSRLS (pg_dump liest mit abgeschalteter Zeilensicherheit), Mitglied von pg_read_all_data
/// (ab PostgreSQL 14), CONNECT auf die Datenbank, INSERT/DELETE auf itdesk.backup_status.</item>
/// <item>SQL Server: Login und Datenbankbenutzer in der Rolle db_backupoperator (sichern, aber nicht lesen) sowie
/// SELECT/INSERT/DELETE auf itdesk.backup_status.</item>
/// </list>
/// </summary>
public static partial class BackupAccount
{
    public const string DefaultName = "itdesk_backup";

    [GeneratedRegex("^[a-z][a-z0-9_]{2,40}$")]
    private static partial Regex SafeName();

    /// <summary>Die üblichen Admin-Konten, die ein Auftrag nicht benutzen darf.</summary>
    public static bool IsAdminName(string user) =>
        user.Trim().Equals("postgres", StringComparison.OrdinalIgnoreCase) || user.Trim().Equals("sa", StringComparison.OrdinalIgnoreCase);

    /// <summary>Kleinbuchstaben, Ziffern und _ – landet in SQL-Befehlen, deshalb streng.</summary>
    public static bool IsValidName(string name) => SafeName().IsMatch(name) && !IsAdminName(name);

    /// <summary>Zufälliges Kennwort, das auch die Kennwortrichtlinie von SQL Server erfüllt. Nur Buchstaben, Ziffern und -.</summary>
    public static string NewPassword()
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ", lower = "abcdefghijkmnopqrstuvwxyz", digits = "23456789";
        var all = upper + lower + digits;
        var chars = RandomNumberGenerator.GetItems<char>(all, 36);
        // Je eine Gruppe sicher dabei, an zufälliger Stelle.
        chars[RandomNumberGenerator.GetInt32(0, 12)] = RandomNumberGenerator.GetItems<char>(upper, 1)[0];
        chars[RandomNumberGenerator.GetInt32(12, 24)] = RandomNumberGenerator.GetItems<char>(lower, 1)[0];
        chars[RandomNumberGenerator.GetInt32(24, 36)] = RandomNumberGenerator.GetItems<char>(digits, 1)[0];
        return new string(chars, 0, 12) + "-" + new string(chars, 12, 12) + "-" + new string(chars, 24, 12);
    }

    /// <summary>Kennzeichen, das ein vorhandenes Konto als Sicherungskonto ausweist (Fehlertext aus dem SQL-Block).</summary>
    private const string ForeignMarker = "itdesk-backup-foreign";

    /// <summary>
    /// Legt das Konto an oder setzt bei einem vorhandenen Sicherungskonto ein neues Kennwort und die Rechte neu. Ein anderes
    /// vorhandenes Konto (Teammitglied, IT-Desk-Rolle, fremde Anwendung) wird nie angefasst: Sonst bekäme es Leserechte auf
    /// alles und ein Kennwort, das hier jemand kennt.
    /// </summary>
    public static async Task<AccountResult> CreateAsync(AccountRequest r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (!IsValidName(r.AccountName))
            return new(false, "", "", "Kontoname: nur Kleinbuchstaben, Ziffern und _, 3 bis 41 Zeichen (z. B. itdesk_backup).");
        if (!BackupJob.IsSafeDatabase(r.Database)) return new(false, "", "", "Datenbank: nur Buchstaben, Ziffern und _ (z. B. itdesk).");
        if (string.IsNullOrWhiteSpace(r.AdminUser) || r.AdminPassword.Length == 0)
            return new(false, "", "", "Gib das Admin-Konto der Datenbank an (z. B. postgres bzw. sa). Es wird nur jetzt benutzt und nicht gespeichert.");

        var password = NewPassword();
        var job = new BackupJob
        {
            Kind = r.Kind, Host = r.Host, Port = r.Port, Database = r.Database, User = r.AdminUser, Password = r.AdminPassword,
            TrustServerCertificate = r.TrustServerCertificate,
        };
        try
        {
            if (r.Kind == DatabaseKind.PostgreSql) await CreatePgAsync(job, r.AccountName, password, ct);
            else await CreateSqlAsync(job, r.AccountName, password, ct);
            return new(true, r.AccountName, password, $"Sicherungskonto „{r.AccountName}“ ist eingerichtet.");
        }
        catch (Exception ex) when (ex.Message.Contains(ForeignMarker, StringComparison.Ordinal))
        {
            return new(false, "", "", $"Ein Konto „{r.AccountName}“ gibt es schon, und es ist kein Sicherungskonto. Wähle einen anderen Namen.");
        }
        catch (Exception ex) when (ex is NpgsqlException or SqlException or InvalidOperationException or TimeoutException)
        {
            return new(false, "", "", "Das Konto ließ sich nicht anlegen: " + Explain(ex));
        }
    }

    private static async Task CreatePgAsync(BackupJob admin, string name, string password, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(BackupRunner.PgConnectionString(admin));
        await conn.OpenAsync(ct);
        if (conn.PostgreSqlVersion.Major < 14)
            throw new InvalidOperationException($"PostgreSQL {conn.PostgreSqlVersion.Major} ist zu alt – das Sicherungskonto braucht Version 14 oder neuer.");
        // Name und Kennwort sind geprüft bzw. selbst erzeugt (nur Buchstaben, Ziffern, _ und -), CREATE ROLE kennt keine Parameter.
        await ExecAsync(conn, $"""
            DO $$ DECLARE r record; BEGIN
              SELECT oid, rolsuper, rolbypassrls, shobj_description(oid, 'pg_authid') AS note INTO r FROM pg_roles WHERE rolname = '{name}';
              IF FOUND THEN
                -- Nur ein Sicherungskonto (gekennzeichnet, oder von einer früheren Version: BYPASSRLS und nur pg_read_all_data).
                IF r.rolsuper
                   OR NOT (coalesce(r.note, '') = 'itdesk-backup' OR r.rolbypassrls)
                   OR EXISTS (SELECT 1 FROM pg_auth_members m JOIN pg_roles g ON g.oid = m.roleid
                              WHERE m.member = r.oid AND g.rolname <> 'pg_read_all_data') THEN
                  RAISE EXCEPTION '{ForeignMarker}';
                END IF;
                ALTER ROLE {name} WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION BYPASSRLS PASSWORD '{password}';
              ELSE
                CREATE ROLE {name} WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION BYPASSRLS PASSWORD '{password}';
              END IF;
            END $$;
            COMMENT ON ROLE {name} IS 'itdesk-backup';
            GRANT CONNECT ON DATABASE "{admin.Database}" TO {name};
            GRANT pg_read_all_data TO {name};
            DO $$ BEGIN
              IF to_regclass('itdesk.backup_status') IS NOT NULL THEN
                GRANT INSERT, DELETE ON itdesk.backup_status TO {name};
                GRANT USAGE ON SEQUENCE itdesk.backup_status_id_seq TO {name};
              END IF;
            END $$;
            """, ct);
    }

    private static async Task CreateSqlAsync(BackupJob admin, string name, string password, CancellationToken ct)
    {
        var dbConnection = new SqlConnectionStringBuilder(BackupRunner.SqlConnectionString(admin)) { InitialCatalog = admin.Database }.ConnectionString;
        // Vorhanden? Dann nur, wenn es ein Sicherungskonto ist: Login mit gleichnamigem Benutzer in dieser Datenbank, der
        // ausschließlich in db_backupoperator ist. Contained Users (Teammitglieder) und fremde Logins bleiben unberührt.
        await using (var check = new SqlConnection(dbConnection))
        {
            await check.OpenAsync(ct);
            await ExecAsync(check, $"""
                IF SUSER_ID(N'{name}') IS NOT NULL OR USER_ID(N'{name}') IS NOT NULL
                BEGIN
                  IF IS_SRVROLEMEMBER(N'sysadmin', N'{name}') = 1
                     OR NOT EXISTS (
                       SELECT 1 FROM sys.database_principals p
                       WHERE p.name = N'{name}' AND p.type = 'S' AND p.sid = SUSER_SID(N'{name}')
                         AND IS_ROLEMEMBER(N'db_backupoperator', N'{name}') = 1
                         AND NOT EXISTS (SELECT 1 FROM sys.database_role_members m
                                         JOIN sys.database_principals g ON g.principal_id = m.role_principal_id
                                         WHERE m.member_principal_id = p.principal_id AND g.name <> N'db_backupoperator'))
                    THROW 50000, N'{ForeignMarker}', 1;
                END
                """, ct);
        }
        await using (var master = new SqlConnection(BackupRunner.SqlConnectionString(admin)))
        {
            await master.OpenAsync(ct);
            await ExecAsync(master, $"""
                IF SUSER_ID(N'{name}') IS NULL
                  CREATE LOGIN [{name}] WITH PASSWORD = N'{password}', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF, DEFAULT_DATABASE = [{admin.Database}];
                ELSE
                  ALTER LOGIN [{name}] WITH PASSWORD = N'{password}';
                ALTER LOGIN [{name}] ENABLE;
                """, ct);
        }
        await using var db = new SqlConnection(dbConnection);
        await db.OpenAsync(ct);
        await ExecAsync(db, $"""
            IF USER_ID(N'{name}') IS NULL CREATE USER [{name}] FOR LOGIN [{name}];
            ALTER ROLE db_backupoperator ADD MEMBER [{name}];
            IF OBJECT_ID(N'itdesk.backup_status') IS NOT NULL GRANT SELECT, INSERT, DELETE ON itdesk.backup_status TO [{name}];
            """, ct);
    }

    /// <summary>Prüft einen Auftrag so, wie der nächste Lauf ihn braucht: Anmeldung, Rechte, Programme.</summary>
    public static async Task<CheckResult> CheckAsync(BackupJob job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        var items = new List<CheckItem>();
        try
        {
            if (job.Kind == DatabaseKind.PostgreSql) await CheckPgAsync(job, items, ct);
            else await CheckSqlAsync(job, items, ct);
        }
        catch (Exception ex) when (ex is NpgsqlException or SqlException or InvalidOperationException or TimeoutException)
        {
            items.Add(new("connect", CheckLevel.Problem, "Anmeldung an der Datenbank fehlgeschlagen: " + Explain(ex)));
            return new(items);
        }
        await CheckToolsAsync(job, items, ct);
        return new(items);
    }

    private static async Task CheckPgAsync(BackupJob job, List<CheckItem> items, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(BackupRunner.PgConnectionString(job));
        await conn.OpenAsync(ct);
        items.Add(new("connect", CheckLevel.Ok, $"Anmeldung als „{job.User}“ an PostgreSQL {conn.PostgreSqlVersion.Major} klappt."));
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT r.rolsuper, r.rolbypassrls,
                   r.rolsuper OR pg_has_role(current_user, 'pg_read_all_data', 'MEMBER'),
                   to_regclass('itdesk.backup_status') IS NULL OR r.rolsuper
                     OR (has_table_privilege('itdesk.backup_status', 'INSERT') AND has_table_privilege('itdesk.backup_status', 'DELETE'))
            FROM pg_roles r WHERE r.rolname = current_user
            """;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        await rd.ReadAsync(ct);
        bool super = rd.GetBoolean(0), bypass = rd.GetBoolean(1), read = rd.GetBoolean(2), report = rd.GetBoolean(3);
        if (super) items.Add(new("admin", CheckLevel.Warning, "Das ist ein Admin-Konto. Leg besser ein eigenes Sicherungskonto an – es darf nur lesen."));
        items.Add(super || (bypass && read)
            ? new("read", CheckLevel.Ok, "Darf alle Daten für die Sicherung lesen.")
            : new("read", CheckLevel.Problem, "Darf nicht alles lesen (es fehlt BYPASSRLS oder pg_read_all_data). Lass das Konto vom Assistenten neu einrichten."));
        items.Add(report
            ? new("report", CheckLevel.Ok, "Darf das Ergebnis an IT-Desk melden.")
            : new("report", CheckLevel.Warning, "Darf das Ergebnis nicht an IT-Desk melden. Lass das Konto vom Assistenten neu einrichten."));
    }

    private static async Task CheckSqlAsync(BackupJob job, List<CheckItem> items, CancellationToken ct)
    {
        await using var conn = new SqlConnection(new SqlConnectionStringBuilder(BackupRunner.SqlConnectionString(job)) { InitialCatalog = job.Database }.ConnectionString);
        await conn.OpenAsync(ct);
        items.Add(new("connect", CheckLevel.Ok, $"Anmeldung als „{job.User}“ an SQL Server {conn.ServerVersion} klappt."));
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT CAST(IS_SRVROLEMEMBER('sysadmin') AS int),
                   CAST(IS_ROLEMEMBER('db_backupoperator') AS int) | CAST(IS_ROLEMEMBER('db_owner') AS int),
                   CASE WHEN OBJECT_ID(N'itdesk.backup_status') IS NULL THEN 1
                        ELSE HAS_PERMS_BY_NAME(N'itdesk.backup_status', 'OBJECT', 'INSERT') & HAS_PERMS_BY_NAME(N'itdesk.backup_status', 'OBJECT', 'DELETE') END
            """;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        await rd.ReadAsync(ct);
        bool sysadmin = rd.GetInt32(0) == 1, backup = rd.GetInt32(1) == 1, report = rd.GetInt32(2) == 1;
        if (sysadmin) items.Add(new("admin", CheckLevel.Warning, "Das ist ein Admin-Konto. Leg besser ein eigenes Sicherungskonto an – es darf nur sichern."));
        items.Add(sysadmin || backup
            ? new("read", CheckLevel.Ok, "Darf die Datenbank sichern.")
            : new("read", CheckLevel.Problem, "Darf die Datenbank nicht sichern (Rolle db_backupoperator fehlt). Lass das Konto vom Assistenten neu einrichten."));
        items.Add(sysadmin || report
            ? new("report", CheckLevel.Ok, "Darf das Ergebnis an IT-Desk melden.")
            : new("report", CheckLevel.Warning, "Darf das Ergebnis nicht an IT-Desk melden. Lass das Konto vom Assistenten neu einrichten."));
    }

    /// <summary>pg_dump bzw. docker vorhanden?</summary>
    private static async Task CheckToolsAsync(BackupJob job, List<CheckItem> items, CancellationToken ct)
    {
        if (job.Container.Length > 0)
        {
            var running = await TryRunAsync("docker", ["inspect", "--format", "{{.State.Running}}", job.Container], ct);
            items.Add(running?.Trim() == "true"
                ? new("tool", CheckLevel.Ok, $"Docker-Container „{job.Container}“ läuft.")
                : new("tool", CheckLevel.Problem, $"Docker-Container „{job.Container}“ nicht gefunden oder gestoppt (docker ps zeigt die Namen)."));
        }
        else if (job.Kind == DatabaseKind.PostgreSql)
        {
            var version = await TryRunAsync("pg_dump", ["--version"], ct);
            items.Add(version is not null
                ? new("tool", CheckLevel.Ok, version.Trim() + " ist vorhanden.")
                : new("tool", CheckLevel.Problem, OperatingSystem.IsWindows()
                    ? "pg_dump fehlt auf diesem Rechner. Installiere die PostgreSQL-Befehlszeilenwerkzeuge (gleiche oder neuere Version als der Server)."
                    : "pg_dump fehlt auf diesem Rechner. Installieren: sudo apt install postgresql-client (gleiche oder neuere Version als der Server)."));
        }
        else if (!Directory.Exists(job.ServerBackupDir))
            items.Add(new("tool", CheckLevel.Problem, $"Der Sicherungsordner „{job.ServerBackupDir}“ existiert auf diesem Rechner nicht."));
        else items.Add(new("tool", CheckLevel.Ok, $"Sicherungsordner „{job.ServerBackupDir}“ ist vorhanden."));
    }

    private static async Task<string?> TryRunAsync(string exe, string[] args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = await p.StandardOutput.ReadToEndAsync(ct);
            await p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            return p.ExitCode == 0 ? output : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; } // Programm nicht gefunden
    }

    private static async Task ExecAsync(System.Data.Common.DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 60;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Häufige Ursachen verständlich; sonst die erste Zeile der Meldung.</summary>
    private static string Explain(Exception ex) => ex switch
    {
        PostgresException { SqlState: "28P01" } => "Anmeldename oder Kennwort stimmt nicht.",
        PostgresException { SqlState: "3D000" } => "Die Datenbank gibt es auf diesem Server nicht.",
        PostgresException { SqlState: "42501" } => "Dem Konto fehlen die Rechte dafür. Nimm ein Admin-Konto (z. B. postgres).",
        SqlException { Number: 18456 } => "Anmeldename oder Kennwort stimmt nicht.",
        SqlException { Number: 4060 } => "Die Datenbank gibt es nicht oder das Konto hat keinen Zugriff darauf.",
        SqlException { Number: 15247 or 15151 or 262 } => "Dem Konto fehlen die Rechte dafür. Nimm ein Admin-Konto (z. B. sa).",
        NpgsqlException { InnerException: System.Net.Sockets.SocketException } or SqlException { Number: -1 or 53 or 2 or 10061 }
            => "Der Datenbankserver ist nicht erreichbar. Stimmen Server und Port?",
        TimeoutException or NpgsqlException { InnerException: TimeoutException } => "Zeitüberschreitung – ist der Server erreichbar?",
        _ => ex.Message.Split('\n')[0].Trim(),
    };
}
