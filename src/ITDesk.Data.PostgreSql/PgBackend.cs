using System.Data;
using System.Data.Common;
using ITDesk.Data.Server;
using Npgsql;

namespace ITDesk.Data.PostgreSql;

/// <summary>PostgreSQL-Teil einer Team-Datenquelle (Npgsql, schlanker Treiber für Native AOT).</summary>
public sealed class PgBackend : ServerBackend
{
    private const string Channel = "itdesk_changes";
    private readonly string _appName;
    private NpgsqlDataSource _ds;

    internal PgBackend(ServerProfile profile, string password, string appName) : base(profile)
    {
        _appName = appName;
        _ds = CreateDataSource(profile, password, appName);
    }

    /// <summary>Verbindungszeichenfolge; der Client meldet dabei seinen Schema-Stand (für die serverseitige Versionssperre).</summary>
    internal static string ConnectionString(ServerProfile p, string password, string applicationName, int clientSchema) => new NpgsqlConnectionStringBuilder
    {
        Host = p.Host,
        Port = p.Port,
        Database = p.Database,
        Username = p.Username,
        Password = password,
        // Angeheftet: verschlüsselt, die Prüfung übernimmt der Rückruf in CreateDataSource (Npgsql erlaubt ihn nur mit Require).
        SslMode = p.Tls switch { TlsMode.Require or TlsMode.Pinned => SslMode.Require, TlsMode.Disable => SslMode.Disable, _ => SslMode.VerifyFull },
        ApplicationName = applicationName,
        Options = $"-c itdesk.client_schema={clientSchema}",
        Timeout = 10,
        CommandTimeout = 60,
        KeepAlive = 30,
        MaxPoolSize = 10,
        // Bei TLS bindet SCRAM die Anmeldung zusätzlich an den verschlüsselten Kanal.
        ChannelBinding = ChannelBinding.Prefer,
    }.ConnectionString;

    /// <summary>Verbindungspool für ein Ziel (schlanker Treiber für Native AOT).</summary>
    internal static NpgsqlDataSource CreateDataSource(ServerProfile p, string password, string applicationName, int clientSchema = PgSchema.ClientSchema)
    {
        var builder = new NpgsqlSlimDataSourceBuilder(ConnectionString(p, password, applicationName, clientSchema));
        builder.EnableTransportSecurity();
        if (p.Tls == TlsMode.Pinned)
        {
            // Genau dieses Zertifikat, sonst keines (Name und Aussteller spielen keine Rolle).
            var pin = ServerCertificates.Fingerprint(ServerCertificates.RequireTrusted(p));
            builder.UseSslClientAuthenticationOptionsCallback(options => options.RemoteCertificateValidationCallback =
                (_, cert, _, _) => cert is not null && ServerCertificates.Fingerprint(cert.GetRawCertData()) == pin);
        }
        return builder.Build();
    }

    public override int ClientSchema => PgSchema.ClientSchema;
    public override int CurrentSchema => PgSchema.CurrentVersion;

    public override async Task<DbConnection> OpenAsync(CancellationToken ct) => await _ds.OpenConnectionAsync(ct);

    public override async Task ChangePasswordAsync(string newPassword)
    {
        var old = _ds;
        _ds = CreateDataSource(Profile, newPassword, _appName);
        await old.DisposeAsync();
    }

    // ---- Dialekt ----

    public override string CurrentUser => "current_user";
    public override string Now => "now()";
    public override string SchemaExistsSql => "SELECT to_regclass('itdesk.schema_info') IS NOT NULL";
    public override string PrivilegedSql => "SELECT rolsuper FROM pg_roles WHERE rolname = current_user";
    public override string IsAdminSql => "SELECT itdesk.is_admin()";

    public override string LogConnectionSql => "SELECT itdesk.log_connect(@item)";
    public override string LogBackupSql => "SELECT itdesk.log_backup(@kind)";
    public override string LogBackupResultSql => "SELECT itdesk.log_backup_result(@kind, @ok)";
    public override string SetOfflinePolicySql => "SELECT itdesk.set_offline_policy(@days)";
    public override string SetPasswordManagerPolicySql => "SELECT itdesk.set_password_manager_policy(@allow)";

    public override string SelectRowsSql(string table) => table switch
    {
        "folders" => "SELECT id, parent_id, NULL::text, version, updated_at, deleted, data, NULL::bytea, NULL::bytea FROM itdesk.folders",
        "entries" => "SELECT id, folder_id, NULL::text, version, updated_at, deleted, data, secret, otp FROM itdesk.entries",
        _ => "SELECT id, folder_id, kind, version, updated_at, deleted, data, secret, NULL::bytea FROM itdesk.objects",
    };

    public override string InsertRowSql(string table) => table switch
    {
        "folders" => "INSERT INTO itdesk.folders(id, parent_id, version, updated_at, deleted, data) VALUES (@id, @parent, @ver, @ts, @del, @data) ON CONFLICT (id) DO NOTHING",
        "entries" => "INSERT INTO itdesk.entries(id, folder_id, version, updated_at, deleted, data, secret, otp) VALUES (@id, @parent, @ver, @ts, @del, @data, @secret, @otp) ON CONFLICT (id) DO NOTHING",
        _ => "INSERT INTO itdesk.objects(id, folder_id, kind, version, updated_at, deleted, data, secret) VALUES (@id, @parent, @kind, @ver, @ts, @del, @data, @secret) ON CONFLICT (id) DO NOTHING",
    };

    public override string ChangedSinceSql => "txid >= @x::xid8";
    public override object MarkerValue(string marker) => marker;

    public override string DeleteSubtreeSql => """
        WITH RECURSIVE sub(id) AS (
            SELECT @id::uuid UNION SELECT f.id FROM itdesk.folders f JOIN sub ON f.parent_id = sub.id WHERE NOT f.deleted),
        e AS (
            UPDATE itdesk.entries SET deleted = true, version = version + 1, updated_at = now(), secret = NULL, otp = NULL
            WHERE folder_id IN (SELECT id FROM sub) AND NOT deleted RETURNING 1)
        UPDATE itdesk.folders SET deleted = true, version = version + 1, updated_at = now()
        WHERE id IN (SELECT id FROM sub) AND id <> @id AND NOT deleted
        """;

    public override string ReadOnlyFoldersSql =>
        "SELECT d FROM itdesk.acl_denied(true) d EXCEPT SELECT d FROM itdesk.acl_denied(false) d";

    public override IsolationLevel SnapshotIsolation => IsolationLevel.RepeatableRead;

    public override System.Text.Encoding AuditEncoding => System.Text.Encoding.UTF8;

    // ---- Sperren und Abgleich ----

    public override Task LockVaultAsync(DbConnection conn, DbTransaction tx, bool exclusive, CancellationToken ct) =>
        ExecAsync(conn, tx, $"SELECT pg_advisory_xact_lock{(exclusive ? "" : "_shared")}({PgSchema.VaultLockKey})", ct);

    // Snapshot-xmin: Alles mit txid >= xmin war im Schnappschuss evtl. noch nicht sichtbar.
    public override Task<string> SyncMarkerAsync(DbConnection conn, DbTransaction? tx, CancellationToken ct) =>
        ScalarAsync<string>(conn, tx, "SELECT pg_snapshot_xmin(pg_current_snapshot())::text", ct);

    public override async Task WatchAsync(DbConnection conn, Action changed, CancellationToken ct)
    {
        var npg = (NpgsqlConnection)conn;
        npg.Notification += (_, e) =>
        {
            if (e.Payload != _appName) changed(); // eigene Änderungen ignorieren
        };
        await ExecAsync(conn, null, $"LISTEN {Channel}", ct);
        while (!ct.IsCancellationRequested) await npg.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
    }

    // ---- Benutzerkonten (Passwörter gehen nur als SCRAM-Hash an den Server) ----

    public override Task CreateLoginAsync(DbConnection conn, DbTransaction tx, string login, string password, ServerRole role, CancellationToken ct) =>
        CallAsync(conn, tx, "SELECT itdesk.admin_create_login(@a, @b, @c)", ct, login, Scram.CreateVerifier(password), role.ToDb());

    public override Task SetRoleAsync(DbConnection conn, DbTransaction tx, string login, ServerRole role, CancellationToken ct) =>
        CallAsync(conn, tx, "SELECT itdesk.admin_set_role(@a, @b)", ct, login, role.ToDb());

    public override Task SetPasswordAsync(DbConnection conn, DbTransaction tx, string login, string password, CancellationToken ct) =>
        CallAsync(conn, tx, "SELECT itdesk.admin_set_password(@a, @b)", ct, login, Scram.CreateVerifier(password));

    public override Task DropLoginAsync(DbConnection conn, DbTransaction tx, string login, CancellationToken ct) =>
        CallAsync(conn, tx, "SELECT itdesk.admin_drop_login(@a)", ct, login);

    // DDL kennt keine Parameter; der SCRAM-Hash besteht nur aus Base64-Zeichen und wird zusätzlich maskiert.
    public override Task SetOwnPasswordAsync(DbConnection conn, DbTransaction tx, string login, string currentPassword, string newPassword, CancellationToken ct) =>
        ExecAsync(conn, tx, $"ALTER ROLE CURRENT_USER PASSWORD {PgSchema.Literal(Scram.CreateVerifier(newPassword))}", ct);

    private static async Task CallAsync(DbConnection conn, DbTransaction tx, string sql, CancellationToken ct, params string[] args)
    {
        await using var cmd = Command(conn, tx, sql);
        for (var i = 0; i < args.Length; i++) Add(cmd, ((char)('a' + i)).ToString(), args[i], DbType.String);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---- Fehler ----

    public override bool IsConnectionProblem(Exception ex) => PgErrors.IsConnectionProblem(ex);
    public override bool IsLoginRejected(Exception ex) => ex is PostgresException { SqlState: "28P01" };
    public override bool IsServerError(Exception ex) => ex is PostgresException;
    public override Exception Translate(Exception ex) => PgErrors.Translate(ex, Profile);

    public override ValueTask DisposeAsync() => _ds.DisposeAsync();
}

/// <summary>Anbieter für PostgreSQL-Datenquellen.</summary>
public sealed class PgProvider : IServerProvider
{
    public static PgProvider Instance { get; } = new();

    public ServerKind Kind => ServerKind.PostgreSql;
    public string SetupAccount => "postgres";
    public string SupportedVersions => $"PostgreSQL {PgSchema.MinServerVersionNum / 10000} bis 18";
    public string ScriptFileName => "itdesk-setup-postgresql.sql";

    public ServerBackend CreateBackend(ServerProfile profile, string password, string applicationName) =>
        new PgBackend(profile, password, applicationName);

    public Task<ServerProbe> ProbeAsync(ServerProfile profile, string password, CancellationToken ct = default) =>
        PgSetup.ProbeAsync(profile, password, ct);

    public Task SetupAsync(ServerProfile profile, string password, string? adminLogin, string? adminPassword,
        IProgress<string>? progress = null, CancellationToken ct = default) =>
        PgSetup.SetupAsync(profile, password, adminLogin, adminPassword, progress, ct);

    public string GenerateScript(string database, string adminLogin, string adminPassword) =>
        PgSetup.GenerateScript(database, adminLogin, adminPassword);

    public IReadOnlyList<SchemaChange> SchemaChanges { get; } =
    [
        new(2, "Schnellerer Abgleich der lokalen Kopie (nur geänderte Einträge werden geholt)"),
        new(3, "Ordnerberechtigungen: Ordner lassen sich auf einzelne Benutzer beschränken", LocksOutOlderClients: true),
        new(4, "Manipulationssicheres Protokoll (Hash-Kette)"),
        new(5, "Schutz vor untergeschobenen Schlüsseln (Administrator-Log, unterschriebene Schlüsselkette)", LocksOutOlderClients: true),
        new(6, "Quantensichere Verschlüsselung im Team (ML-KEM, ML-DSA)", LocksOutOlderClients: true),
        new(7, "Verbindungsprotokoll: wer wann welche Sitzung geöffnet hat"),
        new(8, "Gruppen für Ordnerberechtigungen"),
        new(9, "Richtlinie für Offline-Kopien und Protokoll für Sicherungen"),
        new(10, "Meldungen des Backup-Dienstes an alle Benutzer"),
        new(11, "Protokoll hält fest, ob eine Sicherung oder ein Einspielen geklappt hat"),
        new(12, "Meldungen zur Sicherung ohne Klartext (nur Auftrags-ID und Fehlerart); Richtlinie für Passwortmanager"),
    ];
}
