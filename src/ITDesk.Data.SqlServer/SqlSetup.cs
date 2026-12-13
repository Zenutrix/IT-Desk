using System.Text;
using ITDesk.Core;
using ITDesk.Crypto;
using ITDesk.Data.Server;
using Microsoft.Data.SqlClient;

namespace ITDesk.Data.SqlServer;

/// <summary>
/// Einrichtung einer SQL-Server-Datenbank für IT-Desk: eigenständige Datenbank (CONTAINMENT = PARTIAL) anlegen bzw.
/// umstellen, Snapshot-Isolation einschalten, Schema, Rollen und den ersten Administrator. Läuft mit einem
/// Einrichtungskonto (sysadmin, z. B. <c>sa</c>); dessen Passwort wird nirgends gespeichert. Alternativ erzeugt
/// <see cref="GenerateScript"/> ein sqlcmd-Skript für den DBA.
/// </summary>
public static class SqlSetup
{
    private const string AppName = "IT-Desk Einrichtung";

    private sealed record ServerFacts(string Version, int Major, int Edition, bool SysAdmin, bool DbExists, bool ContainedAuth,
        int Containment, bool Snapshot, bool CanCreateDb)
    {
        public bool IsAzure => Edition is 5 or 8;
        public bool VersionOk => IsAzure || Major >= SqlSchema.MinMajorVersion;
    }

    private static async Task<SqlConnection> ConnectAsync(ServerProfile profile, string password, string? database, CancellationToken ct)
    {
        var conn = new SqlConnection(SqlBackend.ConnectionString(profile, password, AppName, database));
        try
        {
            await conn.OpenAsync(ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private static async Task<ServerFacts> ReadFactsAsync(ServerProfile profile, string password, CancellationToken ct)
    {
        await using var conn = await ConnectAsync(profile, password, "master", ct);
        await using var cmd = ServerBackend.Command(conn, null, """
            SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')),
                   ISNULL(CONVERT(int, SERVERPROPERTY('ProductMajorVersion')), 0),
                   CONVERT(int, SERVERPROPERTY('EngineEdition')),
                   CAST(ISNULL(IS_SRVROLEMEMBER(N'sysadmin'), 0) AS bit),
                   CAST(CASE WHEN DB_ID(@db) IS NULL THEN 0 ELSE 1 END AS bit),
                   CAST(ISNULL((SELECT CONVERT(int, value_in_use) FROM sys.configurations WHERE name = N'contained database authentication'), 0) AS bit),
                   ISNULL((SELECT CONVERT(int, containment) FROM sys.databases WHERE name = @db), 0),
                   CAST(ISNULL((SELECT CONVERT(int, snapshot_isolation_state) FROM sys.databases WHERE name = @db), 0) AS bit),
                   CAST(ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE'), 0) AS bit)
            """);
        ServerBackend.Add(cmd, "db", profile.Database, System.Data.DbType.String);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return new ServerFacts(r.GetString(0), r.GetInt32(1), r.GetInt32(2), r.GetBoolean(3), r.GetBoolean(4), r.GetBoolean(5),
            r.GetInt32(6), r.GetBoolean(7), r.GetBoolean(8));
    }

    private static string VersionText(ServerFacts f) => f.IsAzure ? $"Azure SQL {f.Version}" : $"SQL Server {f.Version}";

    /// <summary>Prüft Erreichbarkeit, Version, Rechte und Zustand der Datenbank.</summary>
    public static async Task<ServerProbe> ProbeAsync(ServerProfile profile, string password, CancellationToken ct = default)
    {
        try
        {
            var f = await ReadFactsAsync(profile, password, ct);
            var version = VersionText(f);
            if (!f.VersionOk)
                return new ServerProbe(f.DbExists ? ServerStatus.NotSetUp : ServerStatus.DatabaseMissing, version, false, f.SysAdmin,
                    $"{version} ist zu alt; IT-Desk benötigt SQL Server 2016 SP1 oder neuer.");

            if (!f.DbExists)
            {
                var canCreate = f.SysAdmin || (f.CanCreateDb && f.ContainedAuth);
                return new ServerProbe(ServerStatus.DatabaseMissing, version, canCreate, f.SysAdmin, canCreate
                    ? $"Die Datenbank „{profile.Database}“ existiert noch nicht und wird bei der Einrichtung angelegt."
                    : $"Die Datenbank „{profile.Database}“ existiert nicht, und das Konto „{profile.Username}“ darf keine anlegen (sysadmin nötig – oder das Skript für den DBA).");
            }

            await using var conn = await ConnectAsync(profile, password, null, ct);
            await SqlBackend.SetClientSchemaAsync(conn, SqlSchema.ClientSchema, ct);
            var owner = await ServerBackend.ScalarAsync<int>(conn, null, "SELECT ISNULL(IS_MEMBER(N'db_owner'), 0)", ct) == 1;
            var can = f.SysAdmin || (owner && f.ContainedAuth && f.Containment == 1 && f.Snapshot);
            var hasSchema = await ServerBackend.ScalarAsync<bool>(conn, null, "SELECT CAST(CASE WHEN OBJECT_ID(N'itdesk.schema_info') IS NULL THEN 0 ELSE 1 END AS bit)", ct);
            if (!hasSchema)
                return new ServerProbe(ServerStatus.NotSetUp, version, can, f.SysAdmin, can
                    ? "IT-Desk ist in dieser Datenbank noch nicht eingerichtet."
                    : "IT-Desk ist in dieser Datenbank noch nicht eingerichtet. Zum Einrichten wird ein sysadmin-Konto (z. B. sa) benötigt – oder das Skript für den DBA.");

            var info = await SchemaInfo.ReadAsync(conn, null, ct);
            // Neuerer Schema-Stand als dieses Programm kennt: Arbeiten darf es (sofern min_client_schema passt), einrichten nie.
            if (info.SchemaVersion > SqlSchema.CurrentVersion)
                return new ServerProbe(ServerStatus.ClientTooOld, version, false, f.SysAdmin,
                    $"Die Datenbank hat Schema-Stand {info.SchemaVersion}, dieses Programm kennt nur bis {SqlSchema.CurrentVersion}. Bitte zuerst IT-Desk aktualisieren – an der Datenbank wird nichts verändert.", info.SchemaVersion);
            var status = info.CheckClient(SqlSchema.ClientSchema) is not null ? ServerStatus.ClientTooOld
                : info.SchemaVersion < SqlSchema.CurrentVersion ? ServerStatus.NeedsUpgrade
                : ServerStatus.Ready;
            return new ServerProbe(status, version, can || (owner && status != ServerStatus.ClientTooOld), f.SysAdmin, status switch
            {
                ServerStatus.ClientTooOld => info.CheckClient(SqlSchema.ClientSchema),
                ServerStatus.NeedsUpgrade => "Die Datenbank hat einen älteren Schema-Stand und muss aktualisiert werden.",
                _ => "IT-Desk ist in dieser Datenbank bereits eingerichtet.",
            }, info.SchemaVersion);
        }
        catch (Exception ex)
        {
            throw SqlErrors.Translate(ex, profile);
        }
    }

    /// <summary>
    /// Richtet die Datenbank ein bzw. aktualisiert das Schema. Mit <paramref name="adminLogin"/> wird zusätzlich der erste
    /// Administrator angelegt; dessen Schlüssel und der Team-Schlüssel entstehen bei seiner ersten Anmeldung im Client.
    /// </summary>
    public static async Task SetupAsync(ServerProfile profile, string password, string? adminLogin, string? adminPassword,
        IProgress<string>? progress = null, CancellationToken ct = default, int? upToVersion = null)
    {
        if (adminLogin is not null)
        {
            if (!ServerProfile.IsValidLogin(adminLogin))
                throw new ArgumentException("Der Benutzername darf nur Kleinbuchstaben, Ziffern, Punkt, Bindestrich und Unterstrich enthalten und muss mit einem Buchstaben beginnen.");
            if (string.IsNullOrEmpty(adminPassword) || adminPassword.Length < ITDesk.Crypto.Vault.MinPasswordLength)
                throw new ArgumentException($"Das Passwort muss mindestens {ITDesk.Crypto.Vault.MinPasswordLength} Zeichen haben.");
            if (string.Equals(adminLogin, profile.Username, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Der IT-Desk-Administrator muss ein eigenes Konto sein, nicht das Einrichtungskonto.");
        }

        try
        {
            var probe = await ProbeAsync(profile, password, ct);
            if (!probe.CanSetUp)
                throw new DataSourceSetupException(probe.Hint ?? "Dieses Konto darf IT-Desk nicht einrichten.");
            if (probe.Status == ServerStatus.ClientTooOld)
                throw new DataSourceSetupException(probe.Hint!);

            var f = await ReadFactsAsync(profile, password, ct);
            var db = SqlSchema.Ident(profile.Database);
            await using (var master = await ConnectAsync(profile, password, "master", ct))
            {
                if (!f.ContainedAuth && f.SysAdmin && !f.IsAzure)
                {
                    progress?.Report("Eigenständige Datenbankbenutzer werden auf dem Server erlaubt …");
                    await ServerBackend.ExecAsync(master, null, "EXEC sp_configure N'contained database authentication', 1; RECONFIGURE;", ct);
                }
                if (!f.DbExists)
                {
                    progress?.Report($"Datenbank „{profile.Database}“ wird angelegt …");
                    await ServerBackend.ExecAsync(master, null, $"CREATE DATABASE {db} CONTAINMENT = PARTIAL", ct);
                }
                else if (f.Containment != 1 && !f.IsAzure)
                {
                    progress?.Report($"Datenbank „{profile.Database}“ wird auf eigenständige Benutzer umgestellt …");
                    await ServerBackend.ExecAsync(master, null, $"ALTER DATABASE {db} SET CONTAINMENT = PARTIAL", ct);
                }
                if (!f.Snapshot)
                    await ServerBackend.ExecAsync(master, null, $"ALTER DATABASE {db} SET ALLOW_SNAPSHOT_ISOLATION ON", ct);
            }

            await using var conn = await ConnectAsync(profile, password, null, ct);
            await SqlSchema.MigrateAsync(conn, progress, ct, upToVersion);

            if (adminLogin is not null)
            {
                progress?.Report($"Administrator „{adminLogin}“ wird angelegt …");
                await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
                await using (var check = ServerBackend.Command(conn, tx, "SELECT CASE WHEN DATABASE_PRINCIPAL_ID(@l) IS NULL THEN 0 ELSE 1 END"))
                {
                    ServerBackend.Add(check, "l", adminLogin, System.Data.DbType.String);
                    if (Convert.ToInt32(await check.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) == 1)
                        throw new DataSourceSetupException($"In der Datenbank gibt es bereits ein Konto „{adminLogin}“. Bitte einen anderen Namen wählen.");
                }
                var dbPassword = await Task.Run(() => DbCredential.Derive(adminPassword!, adminLogin), ct);
                await ServerBackend.ExecAsync(conn, tx, AdminUserSql(adminLogin, SqlSchema.Literal(dbPassword)), ct);
                await tx.CommitAsync(ct);
            }
            progress?.Report("Einrichtung abgeschlossen.");
        }
        catch (Exception ex)
        {
            throw SqlErrors.Translate(ex, profile);
        }
    }

    private static string AdminUserSql(string login, string passwordExpr) =>
        $"CREATE USER {SqlSchema.Ident(login)} WITH PASSWORD = {passwordExpr}, DEFAULT_SCHEMA = itdesk;\n" +
        $"ALTER ROLE itdesk_admin ADD MEMBER {SqlSchema.Ident(login)};\n";

    /// <summary>
    /// sqlcmd-Skript zum manuellen Einrichten durch einen DBA. SQL Server nimmt für Datenbankbenutzer keine Passwort-Hashes
    /// an – das Administrator-Passwort steht deshalb nicht im Skript, sondern wird beim Ausführen als Variable übergeben.
    /// </summary>
    public static string GenerateScript(string database, string adminLogin)
    {
        if (!ServerProfile.IsValidLogin(adminLogin)) throw new ArgumentException("Ungültiger Benutzername.");
        var db = SqlSchema.Ident(database);
        var sb = new StringBuilder();
        sb.Append("-- IT-Desk: Einrichtung der SQL-Server-Datenbank ").Append(database).Append(" (Schema-Stand ").Append(SqlSchema.CurrentVersion).Append(")\n");
        sb.Append("-- Ausführen als sysadmin mit sqlcmd (oder in SSMS im SQLCMD-Modus), z. B.:\n");
        sb.Append("--   sqlcmd -S <server> -U sa -C -i itdesk-setup-sqlserver.sql -v ITDESK_ADMIN_PASSWORD=\"<Login-Passwort>\"\n");
        sb.Append("-- Das Login-Passwort zeigt IT-Desk beim Speichern dieses Skripts an. Es ist aus dem Passwort des Administrators\n");
        sb.Append("-- abgeleitet; das Passwort selbst bekommt der Server nie zu sehen.\n\n");
        sb.Append(":on error exit\n\n");
        sb.Append("EXEC sp_configure N'contained database authentication', 1;\nRECONFIGURE;\nGO\n");
        sb.Append("IF DB_ID(").Append(SqlSchema.Literal(database)).Append(") IS NULL CREATE DATABASE ").Append(db).Append(" CONTAINMENT = PARTIAL;\nGO\n");
        sb.Append("ALTER DATABASE ").Append(db).Append(" SET CONTAINMENT = PARTIAL;\n");
        sb.Append("ALTER DATABASE ").Append(db).Append(" SET ALLOW_SNAPSHOT_ISOLATION ON;\nGO\n");
        sb.Append("USE ").Append(db).Append(";\nGO\n\n");
        sb.Append(SqlSchema.RenderAll());
        sb.Append("-- Erster Administrator (Schlüssel und Team-Schlüssel entstehen bei der ersten Anmeldung in IT-Desk)\n");
        sb.Append(AdminUserSql(adminLogin, "N'$(ITDESK_ADMIN_PASSWORD)'"));
        sb.Append("GO\n");
        return sb.ToString();
    }
}

/// <summary>Anbieter für SQL-Server-Datenquellen.</summary>
public sealed class SqlProvider : IServerProvider
{
    public static SqlProvider Instance { get; } = new();

    public ServerKind Kind => ServerKind.SqlServer;
    public string SetupAccount => "sa";
    public string SupportedVersions => "SQL Server 2016 SP1 bis 2025 (Express, Standard, Enterprise, Developer)";
    public string ScriptFileName => "itdesk-setup-sqlserver.sql";

    public ServerBackend CreateBackend(ServerProfile profile, string password, string applicationName) =>
        new SqlBackend(profile, password, applicationName);

    public Task<ServerProbe> ProbeAsync(ServerProfile profile, string password, CancellationToken ct = default) =>
        SqlSetup.ProbeAsync(profile, password, ct);

    public Task SetupAsync(ServerProfile profile, string password, string? adminLogin, string? adminPassword,
        IProgress<string>? progress = null, CancellationToken ct = default) =>
        SqlSetup.SetupAsync(profile, password, adminLogin, adminPassword, progress, ct);

    public string GenerateScript(string database, string adminLogin, string adminPassword) =>
        SqlSetup.GenerateScript(database, adminLogin);

    public IReadOnlyList<SchemaChange> SchemaChanges { get; } =
    [
        new(2, "Ordnerberechtigungen: Ordner lassen sich auf einzelne Benutzer beschränken", LocksOutOlderClients: true),
        new(3, "Manipulationssicheres Protokoll (Hash-Kette)"),
        new(4, "Schutz vor untergeschobenen Schlüsseln (Administrator-Log, unterschriebene Schlüsselkette)", LocksOutOlderClients: true),
        new(5, "Quantensichere Verschlüsselung im Team (ML-KEM, ML-DSA)", LocksOutOlderClients: true),
        new(6, "Verbindungsprotokoll: wer wann welche Sitzung geöffnet hat"),
        new(7, "Gruppen für Ordnerberechtigungen"),
        new(8, "Richtlinie für Offline-Kopien und Protokoll für Sicherungen"),
        new(9, "Meldungen des Backup-Dienstes an alle Benutzer"),
        new(10, "Protokoll hält fest, ob eine Sicherung oder ein Einspielen geklappt hat"),
        new(11, "Meldungen zur Sicherung ohne Klartext (nur Auftrags-ID und Fehlerart); Richtlinie für Passwortmanager"),
    ];
}
