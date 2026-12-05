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
    public int Port => 51433;
    public int ClientSchema => SqlSchema.ClientSchema;
    public IServerProvider Provider => SqlProvider.Instance;
    public string Database { get; } = "itdesk_t" + Guid.NewGuid().ToString("N")[..10];
    public string SuperPassword { get; } = ServerTestEnvironment.ReadEnv("dev-mssql", "MSSQL_SA_PASSWORD");
    public ServerProfile Setup => new(Host, Port, Database, "sa", TlsMode.Require, ServerKind.SqlServer);
    public string Login(string name) => $"t{name}";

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

    public async Task CreateEmptyDatabaseAsync()
    {
        await using var conn = await SuperAsync("master");
        await ServerBackend.ExecAsync(conn, null, $"CREATE DATABASE [{Database}]", default);
    }

    public async Task<long> CountFoldersAsync(string login, string password, int clientSchema)
    {
        await using var conn = new SqlConnection(SqlBackend.ConnectionString(this.As(login), password, "Test-Client") + ";Pooling=false");
        await conn.OpenAsync();
        await SqlBackend.SetClientSchemaAsync(conn, clientSchema, default);
        return await ServerBackend.ScalarAsync<long>(conn, null, "SELECT COUNT_BIG(*) FROM itdesk.folders", default);
    }

    public async Task ExecAsSuperAsync(string sql)
    {
        await using var conn = await SuperAsync(Database);
        await ServerBackend.ExecAsync(conn, null, sql, default);
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await using var conn = await SuperAsync("master");
        await ServerBackend.ExecAsync(conn, null,
            $"IF DB_ID(N'{Database}') IS NOT NULL BEGIN ALTER DATABASE [{Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Database}]; END", default);
        ServerTestEnvironment.CleanCache();
    }
}

public class SqlDataSourceTests
{
    private static ITestServer Create() => new SqlTestServer();

    [SqlFact] public Task Probe_Setup_And_Bootstrap() => ServerScenarios.Probe_Setup_And_Bootstrap(Create);
    [SqlFact] public Task NotSetUp_Database_Is_Reported() => ServerScenarios.NotSetUp_Database_Is_Reported(Create);
    [SqlFact] public Task Crud_Conflicts_And_Library() => ServerScenarios.Crud_Conflicts_And_Library(Create);
    [SqlFact] public Task Users_Roles_PasswordChange_And_Removal_With_KeyRotation() => ServerScenarios.Users_Roles_PasswordChange_And_Removal_With_KeyRotation(Create);
    [SqlFact] public Task Old_Client_Sees_Nothing() => ServerScenarios.Old_Client_Sees_Nothing(Create);
    [SqlFact] public Task Changes_From_Others_Raise_RemoteChanged() => ServerScenarios.Changes_From_Others_Raise_RemoteChanged(Create);
    [SqlFact] public Task Offline_Copy_Writes_And_Reconnect() => ServerScenarios.Offline_Copy_Writes_And_Reconnect(Create);
    [SqlFact] public Task Offline_Conflict_Keeps_Copy() => ServerScenarios.Offline_Conflict_Keeps_Copy(Create);
    [SqlFact] public Task Folder_Acl_Restricts_Inherits_And_Is_Enforced_By_Server() => ServerScenarios.Folder_Acl_Restricts_Inherits_And_Is_Enforced_By_Server(Create);
    [SqlFact] public Task Audit_Log_Filter_And_Paging() => ServerScenarios.Audit_Log_Filter_And_Paging(Create);
    [SqlFact] public Task Audit_Chain_Detects_Tampering() => ServerScenarios.Audit_Chain_Detects_Tampering(Create);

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
