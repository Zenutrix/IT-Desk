using System.Text;
using ITDesk.Core.Updates;
using Npgsql;

namespace ITDesk.Data.PostgreSql;

/// <summary>
/// Einrichtung einer (meist leeren) PostgreSQL-Datenbank für IT-Desk: Datenbank anlegen, Schema, Rollen und
/// den ersten Administrator. Läuft mit einem Einrichtungskonto (Superuser oder Datenbank-Eigentümer mit CREATEROLE);
/// dessen Passwort wird nirgends gespeichert. Alternativ erzeugt <see cref="GenerateScript"/> ein SQL-Skript für den DBA.
/// </summary>
public static class PgSetup
{
    private const string AppName = "IT-Desk Einrichtung";

    /// <summary>Prüft Erreichbarkeit, Version, Rechte und Zustand der Datenbank.</summary>
    public static async Task<ServerProbe> ProbeAsync(ServerProfile profile, string password, CancellationToken ct = default)
    {
        try
        {
            await using var ds = profile.CreateDataSource(password, AppName);
            await using var conn = await ds.OpenConnectionAsync(ct);
            return await ProbeConnectedAsync(conn, ct);
        }
        catch (PostgresException pe) when (pe.SqlState == "3D000")
        {
            return await ProbeMissingDatabaseAsync(profile, password, ct);
        }
        catch (Exception ex)
        {
            throw PgErrors.Translate(ex, profile);
        }
    }

    private static async Task<ServerProbe> ProbeMissingDatabaseAsync(ServerProfile profile, string password, CancellationToken ct)
    {
        try
        {
            await using var ds = (profile with { Database = "postgres" }).CreateDataSource(password, AppName);
            await using var conn = await ds.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("""
                SELECT current_setting('server_version'), current_setting('server_version_num')::int, rolsuper, rolcreatedb, rolcreaterole
                FROM pg_roles WHERE rolname = current_user
                """, conn);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            var (version, num, super, createDb, createRole) = (r.GetString(0), r.GetInt32(1), r.GetBoolean(2), r.GetBoolean(3), r.GetBoolean(4));
            var can = num >= PgSchema.MinServerVersionNum && (super || (createDb && createRole));
            return new ServerProbe(ServerStatus.DatabaseMissing, version, can, super,
                num < PgSchema.MinServerVersionNum ? VersionHint(version)
                : can ? $"Die Datenbank „{profile.Database}“ existiert noch nicht und wird bei der Einrichtung angelegt."
                : $"Die Datenbank „{profile.Database}“ existiert nicht, und das Konto „{profile.Username}“ darf keine anlegen (CREATEDB + CREATEROLE oder Superuser nötig).");
        }
        catch (Exception ex)
        {
            throw PgErrors.Translate(ex, profile with { Database = "postgres" });
        }
    }

    private static async Task<ServerProbe> ProbeConnectedAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        string version;
        int num;
        bool super, can, hasSchema;
        await using (var cmd = new NpgsqlCommand("""
            SELECT current_setting('server_version'), current_setting('server_version_num')::int, r.rolsuper,
              r.rolsuper OR (r.rolcreaterole AND (SELECT d.datdba = r.oid FROM pg_database d WHERE d.datname = current_database())),
              to_regclass('itdesk.schema_info') IS NOT NULL
            FROM pg_roles r WHERE r.rolname = current_user
            """, conn))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            (version, num, super, can, hasSchema) = (r.GetString(0), r.GetInt32(1), r.GetBoolean(2), r.GetBoolean(3), r.GetBoolean(4));
        }

        if (num < PgSchema.MinServerVersionNum)
            return new ServerProbe(hasSchema ? ServerStatus.Ready : ServerStatus.NotSetUp, version, false, super, VersionHint(version));
        if (!hasSchema)
            return new ServerProbe(ServerStatus.NotSetUp, version, can, super, can
                ? "IT-Desk ist in dieser Datenbank noch nicht eingerichtet."
                : "IT-Desk ist in dieser Datenbank noch nicht eingerichtet. Zum Einrichten wird ein Superuser oder der Eigentümer der Datenbank mit CREATEROLE benötigt – oder das SQL-Skript für den DBA.");

        var info = await SchemaInfo.ReadAsync(conn, null, ct);
        var status = info.CheckClient() is not null ? ServerStatus.ClientTooOld
            : info.SchemaVersion < PgSchema.CurrentVersion ? ServerStatus.NeedsUpgrade
            : ServerStatus.Ready;
        return new ServerProbe(status, version, can, super, status switch
        {
            ServerStatus.ClientTooOld => info.CheckClient(),
            ServerStatus.NeedsUpgrade => "Die Datenbank hat einen älteren Schema-Stand und muss aktualisiert werden.",
            _ => "IT-Desk ist in dieser Datenbank bereits eingerichtet.",
        });
    }

    private static string VersionHint(string version) =>
        $"PostgreSQL {version} ist zu alt; IT-Desk benötigt PostgreSQL {PgSchema.MinServerVersionNum / 10000} oder neuer.";

    /// <summary>
    /// Richtet die Datenbank ein bzw. aktualisiert das Schema. Mit <paramref name="adminLogin"/> wird zusätzlich der erste
    /// Administrator angelegt; dessen Schlüssel und der Team-Schlüssel entstehen bei seiner ersten Anmeldung im Client.
    /// </summary>
    public static async Task SetupAsync(ServerProfile profile, string password, string? adminLogin, string? adminPassword,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (adminLogin is not null)
        {
            if (!ServerProfile.IsValidLogin(adminLogin))
                throw new ArgumentException("Der Benutzername darf nur Kleinbuchstaben, Ziffern, Punkt, Bindestrich und Unterstrich enthalten und muss mit einem Buchstaben beginnen.");
            if (string.IsNullOrEmpty(adminPassword) || adminPassword.Length < ITDesk.Crypto.Vault.MinPasswordLength)
                throw new ArgumentException($"Das Passwort muss mindestens {ITDesk.Crypto.Vault.MinPasswordLength} Zeichen haben.");
            if (adminLogin == profile.Username)
                throw new ArgumentException("Der IT-Desk-Administrator muss ein eigenes Konto sein, nicht das Einrichtungskonto.");
        }

        try
        {
            var probe = await ProbeAsync(profile, password, ct);
            if (!probe.CanSetUp)
                throw new DataSourceSetupException(probe.Hint ?? "Dieses Konto darf IT-Desk nicht einrichten.");
            if (probe.Status == ServerStatus.ClientTooOld)
                throw new DataSourceSetupException(probe.Hint!);

            if (probe.Status == ServerStatus.DatabaseMissing)
            {
                progress?.Report($"Datenbank „{profile.Database}“ wird angelegt …");
                await using var maint = (profile with { Database = "postgres" }).CreateDataSource(password, AppName);
                await using var mconn = await maint.OpenConnectionAsync(ct);
                await PgSchema.ExecAsync(mconn, null, $"CREATE DATABASE {PgSchema.Ident(profile.Database)} ENCODING 'UTF8' TEMPLATE template0", ct);
            }

            await using var ds = profile.CreateDataSource(password, AppName);
            await using var conn = await ds.OpenConnectionAsync(ct);
            await PgSchema.MigrateAsync(conn, profile.Database, progress, ct);

            if (adminLogin is not null)
            {
                progress?.Report($"Administrator „{adminLogin}“ wird angelegt …");
                var roles = new PgSchema.RoleNames((await SchemaInfo.ReadAsync(conn, null, ct)).RolePrefix);
                await using var tx = await conn.BeginTransactionAsync(ct);
                await using (var check = new NpgsqlCommand("SELECT 1 FROM pg_roles WHERE rolname = @l", conn, tx))
                {
                    check.Parameters.AddWithValue("l", adminLogin);
                    if (await check.ExecuteScalarAsync(ct) is not null)
                        throw new DataSourceSetupException($"Auf dem Server gibt es bereits ein Konto „{adminLogin}“. Bitte einen anderen Namen wählen.");
                }
                await PgSchema.ExecAsync(conn, tx, AdminLoginSql(adminLogin, adminPassword!, roles), ct);
                await tx.CommitAsync(ct);
            }
            progress?.Report("Einrichtung abgeschlossen.");
        }
        catch (Exception ex)
        {
            throw PgErrors.Translate(ex, profile);
        }
    }

    private static string AdminLoginSql(string login, string password, PgSchema.RoleNames roles) =>
        $"CREATE ROLE {PgSchema.Ident(login)} LOGIN PASSWORD {PgSchema.Literal(Scram.CreateVerifier(password))};\n" +
        $"GRANT {PgSchema.Ident(roles.Admin)} TO {PgSchema.Ident(login)};\n";

    /// <summary>
    /// SQL-Skript zum manuellen Einrichten (z. B. wenn ein DBA das Schema einspielen soll). Enthält nur den
    /// SCRAM-Hash des Administrator-Passworts, nie das Passwort selbst.
    /// </summary>
    public static string GenerateScript(string database, string adminLogin, string adminPassword)
    {
        if (!ServerProfile.IsValidLogin(adminLogin)) throw new ArgumentException("Ungültiger Benutzername.");
        var sb = new StringBuilder();
        sb.Append("-- IT-Desk: Einrichtung der Datenbank ").Append(database).Append(" (Schema-Stand ").Append(PgSchema.CurrentVersion).Append(")\n");
        sb.Append("-- Ausführen als Superuser, z. B.:  psql -h <server> -U postgres -f itdesk-setup.sql\n");
        sb.Append("-- Enthält nur den SCRAM-Hash des Administrator-Passworts, nicht das Passwort selbst.\n\n");
        sb.Append("\\set ON_ERROR_STOP on\n\n");
        sb.Append("-- Falls die Datenbank noch nicht existiert, die nächste Zeile aktivieren:\n");
        sb.Append("-- CREATE DATABASE ").Append(PgSchema.Ident(database)).Append(" ENCODING 'UTF8' TEMPLATE template0;\n\n");
        sb.Append("\\connect ").Append(PgSchema.Ident(database)).Append("\n\n");
        sb.Append("BEGIN;\n\n");
        sb.Append(PgSchema.RenderAll(database));
        sb.Append("-- Erster Administrator (Schlüssel und Team-Schlüssel entstehen bei der ersten Anmeldung in IT-Desk)\n");
        sb.Append(AdminLoginSql(adminLogin, adminPassword, PgSchema.RolesFor(database)));
        sb.Append("\nCOMMIT;\n");
        return sb.ToString();
    }
}

/// <summary>Zeile <c>itdesk.schema_info</c>.</summary>
internal sealed record SchemaInfo(int SchemaVersion, int MinClientSchema, string MinAppVersion, string RolePrefix)
{
    public static async Task<SchemaInfo> ReadAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT schema_version, min_client_schema, min_app_version, role_prefix FROM itdesk.schema_info WHERE id = 1", conn, tx);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new DataSourceSetupException("Das IT-Desk-Schema ist unvollständig (schema_info fehlt).");
        return new SchemaInfo(r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3));
    }

    /// <summary>Meldung, falls dieses Programm für die Datenbank zu alt ist; sonst null.</summary>
    public string? CheckClient()
    {
        if (MinClientSchema > PgSchema.ClientSchema)
            return "Diese Datenbank erfordert eine neuere IT-Desk-Version. Bitte IT-Desk aktualisieren (Hilfe → Nach Updates suchen).";
        if (PgDataSource.ClientVersion is { } cv && AppVersion.TryParse(cv, out var client)
            && AppVersion.TryParse(MinAppVersion, out var min) && client < min)
            return $"Diese Datenbank erfordert IT-Desk {min} oder neuer (installiert: {client}). Bitte IT-Desk aktualisieren (Hilfe → Nach Updates suchen).";
        return null;
    }
}
