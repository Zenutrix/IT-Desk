using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Net.Sockets;
using ITDesk.Core;
using ITDesk.Data.Server;
using Microsoft.Data.SqlClient;

namespace ITDesk.Data.SqlServer;

/// <summary>SQL-Server-Teil einer Team-Datenquelle (Microsoft.Data.SqlClient).</summary>
public sealed class SqlBackend : ServerBackend
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private readonly string _appName;
    private string _cs;
    private long _seen; // zuletzt gesehener Änderungsstand (@@DBTS) – eigene Änderungen lösen keinen weiteren Abgleich aus

    internal SqlBackend(ServerProfile profile, string password, string appName) : base(profile)
    {
        _appName = appName;
        _cs = ConnectionString(profile, password, appName);
    }

    internal static string ConnectionString(ServerProfile p, string password, string applicationName, string? database = null)
    {
        var b = Builder(p, password, applicationName, database);
        if (p.Tls == TlsMode.Pinned)
        {
            // Angeheftet: SqlClient vergleicht das Zertifikat des Servers byteweise mit der gemerkten Datei. Das ersetzt
            // die Prüfung von Kette und Name; ein Name im Zertifikat ist dann egal.
            ServerCertificates.RequireTrusted(p);
            b.ServerCertificate = ServerCertificates.PathFor(p)!;
        }
        // Zertifikat weiterhin gegen den eingegebenen Namen prüfen, nicht gegen die ersetzte Adresse.
        else if (DataSourceHost(p.Host) != p.Host && !p.Host.Contains(':')) b.HostNameInCertificate = p.Host;
        return b.ConnectionString;
    }

    private static SqlConnectionStringBuilder Builder(ServerProfile p, string password, string applicationName, string? database) => new()
    {
        DataSource = $"tcp:{DataSourceHost(p.Host)},{p.Port}",
        InitialCatalog = database ?? p.Database,
        UserID = p.Username,
        Password = password,
        Encrypt = p.Tls == TlsMode.Disable ? SqlConnectionEncryptOption.Optional : SqlConnectionEncryptOption.Mandatory,
        TrustServerCertificate = p.Tls == TlsMode.Require,
        ApplicationName = applicationName,
        ConnectTimeout = 10,
        CommandTimeout = 60,
        MaxPoolSize = 10,
        // Nach einem Ausfall sofort wieder verbinden können (sonst sperrt der Pool neue Versuche bis zu 5 min).
        PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock,
    };

    /// <summary>
    /// SqlClient versucht bei "localhost" nur ::1 und gibt bei "abgelehnt" auf. Docker veröffentlicht Ports aber nur auf
    /// IPv4, deshalb direkt 127.0.0.1 verwenden (SQL Server selbst lauscht auf beiden). IPv6-Adressen in Klammern.
    /// </summary>
    internal static string DataSourceHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1"
        : host.Contains(':') ? $"[{host}]" : host;

    public override int ClientSchema => SqlSchema.ClientSchema;
    public override int CurrentSchema => SqlSchema.CurrentVersion;

    public override async Task<DbConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqlConnection(_cs);
        try
        {
            await conn.OpenAsync(ct);
            await SetClientSchemaAsync(conn, SqlSchema.ClientSchema, ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    /// <summary>Meldet den Schema-Stand dieses Programms (Versionssperre über Row-Level-Security).</summary>
    internal static async Task SetClientSchemaAsync(SqlConnection conn, int clientSchema, CancellationToken ct)
    {
        await using var cmd = Command(conn, null, "EXEC sp_set_session_context @key = N'itdesk.client_schema', @value = @v, @read_only = 1");
        Add(cmd, "v", clientSchema, DbType.Int32);
        try { await cmd.ExecuteNonQueryAsync(ct); }
        catch (SqlException ex) when (ex.Number == 15664) { /* schon gesetzt (wiederverwendete Verbindung) */ }
    }

    public override Task ChangePasswordAsync(string newPassword)
    {
        var old = _cs;
        _cs = ConnectionString(Profile, newPassword, _appName);
        using var c = new SqlConnection(old);
        SqlConnection.ClearPool(c);
        return Task.CompletedTask;
    }

    // ---- Dialekt ----

    // Eigenständige Datenbanken vergleichen Systemnamen mit einer eigenen Sortierung – an die Spalten anpassen.
    public override string CurrentUser => "(USER_NAME() COLLATE DATABASE_DEFAULT)";
    public override string Now => "SYSDATETIMEOFFSET()";
    public override string SchemaExistsSql => "SELECT CAST(CASE WHEN OBJECT_ID(N'itdesk.schema_info') IS NULL THEN 0 ELSE 1 END AS bit)";
    public override string PrivilegedSql => "SELECT CAST(CASE WHEN IS_SRVROLEMEMBER(N'sysadmin') = 1 OR IS_MEMBER(N'db_owner') = 1 THEN 1 ELSE 0 END AS bit)";
    public override string IsAdminSql => "SELECT CAST(ISNULL(IS_MEMBER(N'itdesk_admin'), 0) AS bit)";

    public override string LogConnectionSql => "EXEC itdesk.log_connect @p_item = @item";
    public override string LogBackupSql => "EXEC itdesk.log_backup @p_kind = @kind";
    public override string LogBackupResultSql => "EXEC itdesk.log_backup_result @p_kind = @kind, @p_ok = @ok";
    public override string SetOfflinePolicySql => "EXEC itdesk.set_offline_policy @p_days = @days";
    public override string SetPasswordManagerPolicySql => "EXEC itdesk.set_password_manager_policy @p_allow = @allow";

    public override string SelectRowsSql(string table) => table switch
    {
        "folders" => "SELECT id, parent_id, CAST(NULL AS nvarchar(32)), version, updated_at, deleted, data, CAST(NULL AS varbinary(max)), CAST(NULL AS varbinary(max)) FROM itdesk.folders",
        "entries" => "SELECT id, folder_id, CAST(NULL AS nvarchar(32)), version, updated_at, deleted, data, secret, otp FROM itdesk.entries",
        _ => "SELECT id, folder_id, kind, version, updated_at, deleted, data, secret, CAST(NULL AS varbinary(max)) FROM itdesk.objects",
    };

    public override string InsertRowSql(string table) => table switch
    {
        "folders" => """
            INSERT INTO itdesk.folders(id, parent_id, version, updated_at, deleted, data) SELECT @id, @parent, @ver, @ts, @del, @data
            WHERE NOT EXISTS (SELECT 1 FROM itdesk.folders WITH (UPDLOCK, HOLDLOCK) WHERE id = @id)
            """,
        "entries" => """
            INSERT INTO itdesk.entries(id, folder_id, version, updated_at, deleted, data, secret, otp) SELECT @id, @parent, @ver, @ts, @del, @data, @secret, @otp
            WHERE NOT EXISTS (SELECT 1 FROM itdesk.entries WITH (UPDLOCK, HOLDLOCK) WHERE id = @id)
            """,
        _ => """
            INSERT INTO itdesk.objects(id, folder_id, kind, version, updated_at, deleted, data, secret) SELECT @id, @parent, @kind, @ver, @ts, @del, @data, @secret
            WHERE NOT EXISTS (SELECT 1 FROM itdesk.objects WITH (UPDLOCK, HOLDLOCK) WHERE id = @id)
            """,
    };

    public override string ChangedSinceSql => "rv >= @x";

    public override object MarkerValue(string marker) => Convert.FromHexString(marker.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? marker[2..] : marker);

    public override string DeleteSubtreeSql => """
        DECLARE @sub TABLE(id uniqueidentifier PRIMARY KEY);
        WITH sub(id, depth) AS (
            SELECT @id, 0
            UNION ALL
            SELECT f.id, s.depth + 1 FROM itdesk.folders f JOIN sub s ON f.parent_id = s.id WHERE f.deleted = 0 AND s.depth < 1000)
        INSERT INTO @sub(id) SELECT DISTINCT id FROM sub OPTION (MAXRECURSION 1001);
        UPDATE itdesk.entries SET deleted = 1, version = version + 1, updated_at = SYSDATETIMEOFFSET(), secret = NULL, otp = NULL
        WHERE folder_id IN (SELECT id FROM @sub) AND deleted = 0;
        UPDATE itdesk.folders SET deleted = 1, version = version + 1, updated_at = SYSDATETIMEOFFSET()
        WHERE id IN (SELECT id FROM @sub) AND id <> @id AND deleted = 0;
        """;

    public override string ReadOnlyFoldersSql =>
        "SELECT id FROM itdesk.fn_acl_denied(1) EXCEPT SELECT id FROM itdesk.fn_acl_denied(0)";

    public override IsolationLevel SnapshotIsolation => IsolationLevel.Snapshot;

    public override System.Text.Encoding AuditEncoding => System.Text.Encoding.Unicode;

    // ---- Sperren und Abgleich ----

    public override Task LockVaultAsync(DbConnection conn, DbTransaction tx, bool exclusive, CancellationToken ct) =>
        SqlSchema.AppLockAsync((SqlConnection)conn, (SqlTransaction)tx, SqlSchema.VaultLock, exclusive, ct);

    // Kleinste noch aktive rowversion: Alles darunter ist abgeschlossen und im folgenden Schnappschuss sichtbar.
    public override async Task<string> SyncMarkerAsync(DbConnection conn, DbTransaction? tx, CancellationToken ct)
    {
        await using var cmd = Command(conn, tx, "SELECT CONVERT(varchar(18), MIN_ACTIVE_ROWVERSION(), 1), CONVERT(bigint, @@DBTS)");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        var marker = r.GetString(0);
        Interlocked.Exchange(ref _seen, r.GetInt64(1));
        return marker;
    }

    // SQL Server kennt kein LISTEN/NOTIFY: kurz und billig nachsehen, ob sich der Änderungszähler der Datenbank bewegt hat.
    public override async Task WatchAsync(DbConnection conn, Action changed, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(PollInterval, ct);
            var now = await ScalarAsync<long>(conn, null, "SELECT CONVERT(bigint, @@DBTS)", ct);
            if (now > Interlocked.Read(ref _seen))
            {
                Interlocked.Exchange(ref _seen, now);
                changed();
            }
        }
    }

    // ---- Benutzerkonten ----
    // SQL Server nimmt für Datenbankbenutzer keine Passwort-Hashes an; das Passwort geht über die (verschlüsselte)
    // Verbindung als Parameter an die Prozedur und wird vom Server nur als Hash gespeichert.

    public override Task CreateLoginAsync(DbConnection conn, DbTransaction tx, string login, string password, ServerRole role, CancellationToken ct) =>
        CallAsync(conn, tx, "EXEC itdesk.admin_create_login @a, @b, @c", ct, login, password, role.ToDb());

    public override Task SetRoleAsync(DbConnection conn, DbTransaction tx, string login, ServerRole role, CancellationToken ct) =>
        CallAsync(conn, tx, "EXEC itdesk.admin_set_role @a, @b", ct, login, role.ToDb());

    public override Task SetPasswordAsync(DbConnection conn, DbTransaction tx, string login, string password, CancellationToken ct) =>
        CallAsync(conn, tx, "EXEC itdesk.admin_set_password @a, @b", ct, login, password);

    public override Task DropLoginAsync(DbConnection conn, DbTransaction tx, string login, CancellationToken ct) =>
        CallAsync(conn, tx, "EXEC itdesk.admin_drop_login @a", ct, login);

    // Eigenes Passwort: mit OLD_PASSWORD darf jeder Datenbankbenutzer sein eigenes ändern (DDL kennt keine Parameter).
    public override Task SetOwnPasswordAsync(DbConnection conn, DbTransaction tx, string login, string currentPassword, string newPassword, CancellationToken ct) =>
        ExecAsync(conn, tx, $"ALTER USER {SqlSchema.Ident(login)} WITH PASSWORD = {SqlSchema.Literal(newPassword)} OLD_PASSWORD = {SqlSchema.Literal(currentPassword)}", ct);

    private static async Task CallAsync(DbConnection conn, DbTransaction tx, string sql, CancellationToken ct, params string[] args)
    {
        await using var cmd = Command(conn, tx, sql);
        for (var i = 0; i < args.Length; i++) Add(cmd, ((char)('a' + i)).ToString(), args[i], DbType.String);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---- Fehler ----

    public override bool IsConnectionProblem(Exception ex) => SqlErrors.IsConnectionProblem(ex);
    public override bool IsLoginRejected(Exception ex) => ex is SqlException { Number: 18456 };
    public override bool IsServerError(Exception ex) => ex is SqlException;
    public override Exception Translate(Exception ex) => SqlErrors.Translate(ex, Profile);

    public override ValueTask DisposeAsync()
    {
        using var c = new SqlConnection(_cs);
        SqlConnection.ClearPool(c);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Übersetzt Treiber- und Serverfehler in verständliche Meldungen.</summary>
internal static class SqlErrors
{
    // Netzwerk, Zeitüberschreitung, Server fährt herunter/startet, Verbindung getrennt.
    private static readonly HashSet<int> ConnectionNumbers = [-2, 2, 53, 64, 121, 233, 258, 10053, 10054, 10060, 10061, 11001, 40613, 4221, 6005, 17142, 18401, 17197];

    public static bool IsConnectionProblem(Exception ex) => ex switch
    {
        SqlException se => ConnectionNumbers.Contains(se.Number) || se.Class >= 20 || se.InnerException is SocketException or Win32Exception,
        SocketException or TimeoutException => true,
        InvalidOperationException ioe when ioe.Message.Contains("connection", StringComparison.OrdinalIgnoreCase) && ioe.Message.Contains("closed", StringComparison.OrdinalIgnoreCase) => true,
        _ => false,
    };

    public static Exception Translate(Exception ex, ServerProfile profile)
    {
        if (ex is DataSourceException or WrongPasswordException or ConflictException or OperationCanceledException or ArgumentException)
            return ex;
        var target = $"{profile.Host}:{profile.Port}";
        if (ex is not SqlException se) return ex is SocketException or TimeoutException
            ? new DataSourceException($"Der Datenbankserver {target} ist nicht erreichbar.", ex) : ex;

        var msg = se.Message;
        if (msg.Contains("certificate", StringComparison.OrdinalIgnoreCase) || msg.Contains("Zertifikat", StringComparison.OrdinalIgnoreCase))
            return new DataSourceException(profile.Tls == TlsMode.VerifyFull
                ? $"Die verschlüsselte Verbindung zu {target} ist fehlgeschlagen: Das Server-Zertifikat ist nicht vertrauenswürdig oder passt nicht zum Namen. Zertifikat installieren oder Verbindung „Verschlüsselt, Zertifikat nicht prüfen“ wählen."
                : $"Die verschlüsselte Verbindung zu {target} ist fehlgeschlagen: {msg}", ex);

        return se.Number switch
        {
            18456 => new WrongPasswordException("Benutzername oder Passwort ist falsch."),
            4060 => new ServerNotSetUpException($"Die Datenbank „{profile.Database}“ auf {target} existiert nicht oder ist für dieses Konto nicht freigegeben."),
            229 or 230 or 262 or 300 or 15247 => new DataSourceException("Dafür fehlen die Rechte (Rolle „Nur lesen“ oder kein Administrator).", ex),
            >= 50000 and < 50100 => new DataSourceException(msg, ex),
            2627 or 2601 when msg.Contains("pk_users", StringComparison.OrdinalIgnoreCase) => new DataSourceException("Diesen Benutzer gibt es bereits.", ex),
            2627 or 2601 => new ConflictException("Der Datensatz wurde gleichzeitig von jemand anderem angelegt. Die Ansicht wird neu geladen."),
            15118 or 15116 or 15115 or 15114 => new DataSourceException("Das Passwort erfüllt die Kennwortrichtlinie des SQL Servers nicht (Länge bzw. Groß-/Kleinbuchstaben, Ziffern, Sonderzeichen).", ex),
            15151 => new DataSourceException("Das Konto existiert in der Datenbank nicht.", ex),
            33504 => new DataSourceException("Der Server hat die Änderung abgelehnt: Für diesen Ordner (oder einen Unterordner darin) fehlen dir die Rechte (Ordnerberechtigungen) – oder diese IT-Desk-Version ist für die Datenbank zu alt.", ex),
            3952 => new DataSourceSetupException("In der Datenbank ist die Snapshot-Isolation nicht eingeschaltet. Bitte „Server einrichten“ erneut ausführen (oder ALLOW_SNAPSHOT_ISOLATION ON setzen)."),
            1205 => new ConflictException("Die Änderung kollidierte mit einer gleichzeitigen Änderung. Bitte noch einmal versuchen."),
            _ when IsConnectionProblem(se) => new DataSourceException($"Der Datenbankserver {target} ist nicht erreichbar.", ex),
            _ => new DataSourceException($"Datenbankfehler: {msg} ({se.Number})", ex),
        };
    }
}
