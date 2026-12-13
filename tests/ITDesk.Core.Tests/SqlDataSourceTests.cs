using ITDesk.Data.Server;
using ITDesk.Data.SqlServer;
using Microsoft.Data.SqlClient;

namespace ITDesk.Core.Tests;

/// <summary>
/// Integrationstests gegen einen echten SQL Server (tools/dev-mssql). Laufen nur mit <c>ITDESK_TEST_MSSQL=1</c>;
/// das sa-Passwort wird aus <c>tools/dev-mssql/.env</c> gelesen. Jeder Test arbeitet in einer eigenen, danach
/// gelöschten Datenbank (Benutzer existieren nur darin).
/// </summary>
public sealed class SqlFactAttribute : FactAttribute
{
    public SqlFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ITDESK_TEST_MSSQL") != "1")
            Skip = "SQL-Server-Integrationstest: ITDESK_TEST_MSSQL=1 setzen und tools/dev-mssql starten.";
    }
}

public sealed class SqlTestServer : ITestServer
{
    static SqlTestServer() => ServerTestEnvironment.Init();

    public string Host => "127.0.0.1";
    // Standard: tools/dev-mssql. Gegen einen anderen Server (z. B. einen mit itdesk-server-setup.sh
    // eingerichteten) über ITDESK_TEST_MSSQL_PORT und ITDESK_TEST_MSSQL_PASSWORD.
    public int Port { get; } = int.TryParse(Environment.GetEnvironmentVariable("ITDESK_TEST_MSSQL_PORT"), out var p) ? p : 51433;
    public int ClientSchema => SqlSchema.ClientSchema;
    public IServerProvider Provider => SqlProvider.Instance;
    public string Database { get; } = "itdesk_t" + Guid.NewGuid().ToString("N")[..10];
    public string SuperPassword { get; } = Environment.GetEnvironmentVariable("ITDESK_TEST_MSSQL_PASSWORD") is { Length: > 0 } pw
        ? pw : ServerTestEnvironment.ReadEnv("dev-mssql", "MSSQL_SA_PASSWORD");
    public ServerProfile Setup => new(Host, Port, Database, "sa", TlsMode.Require, ServerKind.SqlServer);
    private readonly System.Collections.Concurrent.ConcurrentBag<string> _logins = [];
    public string Login(string name)
    {
        var login = $"t{name}";
        _logins.Add(login);
        return login;
    }

    private async Task<SqlConnection> SuperAsync(string database)
    {
        var conn = new SqlConnection(new SqlConnectionStringBuilder
        {
            DataSource = $"tcp:{Host},{Port}", InitialCatalog = database, UserID = "sa", Password = SuperPassword,
            TrustServerCertificate = true, Pooling = false,
        }.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    public Task SetUpSchemaAsync(int upToVersion) =>
        ITDesk.Data.SqlServer.SqlSetup.SetupAsync(Setup, SuperPassword, null, null, upToVersion: upToVersion);

    public async Task CreateEmptyDatabaseAsync()
    {
        await using var conn = await SuperAsync("master");
        await ServerBackend.ExecAsync(conn, null, $"CREATE DATABASE [{Database}]", default);
    }

    public async Task<long> CountFoldersAsync(string login, string password, int clientSchema)
    {
        await using var conn = new SqlConnection(SqlBackend.ConnectionString(this.As(login), ITDesk.Crypto.DbCredential.Derive(password, login), "Test-Client") + ";Pooling=false");
        await conn.OpenAsync();
        await SqlBackend.SetClientSchemaAsync(conn, clientSchema, default);
        return await ServerBackend.ScalarAsync<long>(conn, null, "SELECT COUNT_BIG(*) FROM itdesk.folders", default);
    }

    /// <summary>
    /// Als Betreiber ausführen. Anders als ein PostgreSQL-Superuser unterliegt auch <c>sa</c> der Zeilenfilterung und dem
    /// Schutz-Trigger für Signaturschlüssel; ein böswilliger Betreiber schaltet beides einfach ab. Deshalb hier ebenso
    /// (sonst träfen Manipulationen keine Zeile bzw. würden abgewiesen, und die Tests prüften nichts).
    /// </summary>
    public async Task<System.Data.Common.DbConnection> OpenSuperAsync() => await SuperAsync(Database);

    public async Task ExecAsSuperAsync(string sql)
    {
        await using var conn = await SuperAsync(Database);
        await ServerBackend.ExecAsync(conn, null, $"""
            IF OBJECT_ID(N'itdesk.p_client', N'SP') IS NOT NULL ALTER SECURITY POLICY itdesk.p_client WITH (STATE = OFF);
            IF OBJECT_ID(N'itdesk.trg_users_signing', N'TR') IS NOT NULL DISABLE TRIGGER itdesk.trg_users_signing ON itdesk.users;
            {sql};
            IF OBJECT_ID(N'itdesk.trg_users_signing', N'TR') IS NOT NULL ENABLE TRIGGER itdesk.trg_users_signing ON itdesk.users;
            IF OBJECT_ID(N'itdesk.p_client', N'SP') IS NOT NULL ALTER SECURITY POLICY itdesk.p_client WITH (STATE = ON);
            """, default);
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await using var conn = await SuperAsync("master");
        await ServerBackend.ExecAsync(conn, null,
            $"IF DB_ID(N'{Database}') IS NOT NULL BEGIN ALTER DATABASE [{Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Database}]; END", default);
        ServerTestEnvironment.CleanCache(this, _logins);
    }
}

public class SqlDataSourceTests
{
    private static ITestServer Create() => new SqlTestServer();

    [SqlFact] public Task Probe_Setup_And_Bootstrap() => ServerScenarios.Probe_Setup_And_Bootstrap(Create);
    [SqlFact] public Task NotSetUp_Database_Is_Reported() => ServerScenarios.NotSetUp_Database_Is_Reported(Create);
    [SqlFact] public Task Skipped_Schema_Updates_Are_Applied_Step_By_Step() => ServerScenarios.Skipped_Schema_Updates_Are_Applied_Step_By_Step(Create);
    [SqlFact] public Task Older_Program_Never_Changes_A_Newer_Schema() => ServerScenarios.Older_Program_Never_Changes_A_Newer_Schema(Create);
    [SqlFact] public Task Outdated_Schema_Is_Reported_With_Changes() => ServerScenarios.Outdated_Schema_Is_Reported_With_Changes(Create);
    [SqlFact] public Task Crud_Conflicts_And_Library() => ServerScenarios.Crud_Conflicts_And_Library(Create);
    [SqlFact] public Task Users_Roles_PasswordChange_And_Removal_With_KeyRotation() => ServerScenarios.Users_Roles_PasswordChange_And_Removal_With_KeyRotation(Create);
    [SqlFact] public Task Old_Client_Sees_Nothing() => ServerScenarios.Old_Client_Sees_Nothing(Create);
    [SqlFact] public Task Changes_From_Others_Raise_RemoteChanged() => ServerScenarios.Changes_From_Others_Raise_RemoteChanged(Create);
    [SqlFact] public Task Offline_Copy_Writes_And_Reconnect() => ServerScenarios.Offline_Copy_Writes_And_Reconnect(Create);
    [SqlFact] public Task Work_Offline_On_Request_And_Reconnect() => ServerScenarios.Work_Offline_On_Request_And_Reconnect(Create);
    [SqlFact] public Task Outdated_Client_Opens_Copy_ReadOnly() => ServerScenarios.Outdated_Client_Opens_Copy_ReadOnly(Create);
    [SqlFact] public Task Attachments_Roundtrip() => ServerScenarios.Attachments_Roundtrip(Create);
    [SqlFact] public Task Offline_Conflict_Keeps_Copy() => ServerScenarios.Offline_Conflict_Keeps_Copy(Create);
    [SqlFact] public Task Offline_Copy_Expires_After_Policy_Days() => ServerScenarios.Offline_Copy_Expires_After_Policy_Days(Create);
    [SqlFact] public Task Offline_Expiry_Keeps_Unsent_Changes() => ServerScenarios.Offline_Expiry_Keeps_Unsent_Changes(Create);
    [SqlFact] public Task Password_Manager_Sync_Needs_Team_Policy() => ServerScenarios.Password_Manager_Sync_Needs_Team_Policy(Create);
    [SqlFact] public Task Backup_Service_Problems_Reach_All_Users() => ServerScenarios.Backup_Service_Problems_Reach_All_Users(Create);
    [SqlFact] public Task Backups_Need_Admin_And_Connection_And_Alert_Other_Admins() => ServerScenarios.Backups_Need_Admin_And_Connection_And_Alert_Other_Admins(Create);
    [SqlFact] public Task Offline_Edit_And_Delete_Never_Lose_Work() => ServerScenarios.Offline_Edit_And_Delete_Never_Lose_Work(Create);
    [SqlFact] public Task Folder_Acl_Restricts_Inherits_And_Is_Enforced_By_Server() => ServerScenarios.Folder_Acl_Restricts_Inherits_And_Is_Enforced_By_Server(Create);
    [SqlFact] public Task Folder_Acl_Groups_Grant_Access_And_Are_Enforced_By_Server() => ServerScenarios.Folder_Acl_Groups_Grant_Access_And_Are_Enforced_By_Server(Create);
    [SqlFact] public Task Audit_Log_Filter_And_Paging() => ServerScenarios.Audit_Log_Filter_And_Paging(Create);
    [SqlFact] public Task Connections_Are_Logged_Per_User_In_The_Chain() => ServerScenarios.Connections_Are_Logged_Per_User_In_The_Chain(Create);
    [SqlFact] public Task Backup_Restores_Into_Empty_Server() => ServerScenarios.Backup_Restores_Into_Empty_Server(Create);
    [SqlFact] public Task Deferred_Sync_Sends_Everything_At_Once() => ServerScenarios.Deferred_Sync_Sends_Everything_At_Once(Create);
    [SqlFact] public Task Ten_Thousand_Entries_Restore_And_Load() => ServerScenarios.Ten_Thousand_Entries_Restore_And_Load(Create);
    [SqlFact] public Task Audit_Chain_Detects_Tampering() => ServerScenarios.Audit_Chain_Detects_Tampering(Create);
    [SqlFact] public Task Legacy_Login_Only_With_Consent_And_Never_After_Migration() => ServerScenarios.Legacy_Login_Only_With_Consent_And_Never_After_Migration(Create);
    [SqlFact] public Task Removed_User_Delivered_By_Server_Blocks_Rotation() => ServerScenarios.Removed_User_Delivered_By_Server_Blocks_Rotation(Create);
    [SqlFact] public Task Key_Chain_And_Key_Proofs_Stop_Substituted_Keys() => ServerScenarios.Key_Chain_And_Key_Proofs_Stop_Substituted_Keys(Create);
    [SqlFact] public Task Setup_Creates_Admin_Log_And_Signed_Chain() => ServerScenarios.Setup_Creates_Admin_Log_And_Signed_Chain(Create);
    [SqlFact] public Task Tampered_Admin_Log_Is_Rejected() => ServerScenarios.Tampered_Admin_Log_Is_Rejected(Create);
    [SqlFact] public Task Schema4_Database_Gets_Admin_Log_On_First_Admin_Login() => ServerScenarios.Schema4_Database_Gets_Admin_Log_On_First_Admin_Login(Create);
    [SqlFact] public Task Removed_User_Cannot_Smuggle_Key_With_Old_Proof() => ServerScenarios.Removed_User_Cannot_Smuggle_Key_With_Old_Proof(Create);
    [SqlFact] public Task Promotion_Needs_Fingerprint_And_Causes_No_False_Alarm() => ServerScenarios.Promotion_Needs_Fingerprint_And_Causes_No_False_Alarm(Create);
    [SqlFact] public Task Unconfirmed_Admin_Cannot_Sign() => ServerScenarios.Unconfirmed_Admin_Cannot_Sign(Create);
    [SqlFact] public Task Admin_Password_Reset_Drops_Confirmation() => ServerScenarios.Admin_Password_Reset_Drops_Confirmation(Create);
    [SqlFact] public Task Ssh_Key_Bound_To_Folder_Follows_Folder_Acl() => ServerScenarios.Ssh_Key_Bound_To_Folder_Follows_Folder_Acl(Create);

    [Fact]
    public void Script_Contains_No_Password()
    {
        var sql = SqlProvider.Instance.GenerateScript("itdesk", "admin.anna", "Sehr-Geheim-123");
        Assert.DoesNotContain("Sehr-Geheim-123", sql);
        Assert.Contains("$(ITDESK_ADMIN_PASSWORD)", sql);
        Assert.Contains("CREATE SCHEMA itdesk", sql);
        Assert.Contains("CONTAINMENT = PARTIAL", sql);
        Assert.Contains("ALTER ROLE itdesk_admin ADD MEMBER [admin.anna]", sql);
    }

    [Fact]
    public void Localhost_Uses_Ipv4_But_Checks_Certificate_Name()
    {
        var cs = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(ITDesk.Data.SqlServer.SqlBackend.ConnectionString(
            new ServerProfile("localhost", 1433, "itdesk", "anna", TlsMode.VerifyFull, ServerKind.SqlServer), "x", "test"));
        Assert.Equal("tcp:127.0.0.1,1433", cs.DataSource);
        Assert.Equal("localhost", cs.HostNameInCertificate);

        cs = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(ITDesk.Data.SqlServer.SqlBackend.ConnectionString(
            new ServerProfile("fe80::1", 1433, "itdesk", "anna", TlsMode.VerifyFull, ServerKind.SqlServer), "x", "test"));
        Assert.Equal("tcp:[fe80::1],1433", cs.DataSource);
        Assert.True(string.IsNullOrEmpty(cs.HostNameInCertificate));
    }

    [SqlFact]
    public async Task Pinned_Certificate_Is_Checked_By_The_Driver()
    {
        await using var server = new SqlTestServer();
        await server.CreateEmptyDatabaseAsync();
        // Eigener Name (localhost statt 127.0.0.1): Das gemerkte Zertifikat gilt je Server, andere Tests bleiben unberührt.
        var pinned = server.Setup with { Host = "localhost", Tls = TlsMode.Pinned };
        ServerCertificates.Forget(pinned);

        // Noch nicht vertraut: keine Verbindung, klare Meldung.
        var untrusted = await Assert.ThrowsAsync<ServerCertificateException>(() => SqlProvider.Instance.ProbeAsync(pinned, server.SuperPassword));
        Assert.False(untrusted.Changed);

        var der = await ServerCertificates.FetchAsync(pinned);
        ServerCertificates.Trust(pinned, der);
        await using (var db = SqlProvider.Instance.CreateBackend(pinned, server.SuperPassword, "test"))
        await using (var conn = await db.OpenAsync(default))
            Assert.Equal(1, await ServerBackend.ScalarAsync<int>(conn, null, "SELECT 1", default));

        // Anderes Zertifikat gemerkt (wie nach einem Austausch auf dem Server): Treiber lehnt ab, die Prüfung erkennt den Wechsel.
        using var key = System.Security.Cryptography.ECDsa.Create();
        using var other = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=anders", key,
            System.Security.Cryptography.HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        ServerCertificates.Trust(pinned, other.RawData);
        await using (var db = SqlProvider.Instance.CreateBackend(pinned, server.SuperPassword, "test"))
            await Assert.ThrowsAnyAsync<Exception>(async () => { await using var c = await db.OpenAsync(default); });
        var changed = await ServerCertificates.CheckChangedAsync(pinned);
        Assert.NotNull(changed);
        Assert.True(changed.Changed);
        Assert.Equal(der, changed.Presented);
        ServerCertificates.Forget(pinned);
    }

    [Fact]
    public void Migration_Batches_Split_On_Go()
    {
        var m = SqlSchema.Migrations[0];
        var batches = m.Batches.ToList();
        Assert.True(batches.Count > 10);
        Assert.All(batches, b => Assert.DoesNotMatch(@"(?m)^\s*GO\s*$", b));
        Assert.Contains(batches, b => b.StartsWith("CREATE PROCEDURE itdesk.admin_drop_login", StringComparison.Ordinal));
    }
}
