using ITDesk.Data.PostgreSql;
using ITDesk.Data.Server;
using Npgsql;

namespace ITDesk.Core.Tests;

/// <summary>
/// Integrationstests gegen einen echten PostgreSQL-Server (tools/dev-postgres). Laufen nur mit
/// <c>ITDESK_TEST_PG=1</c>; das Superuser-Passwort wird aus <c>tools/dev-postgres/.env</c> gelesen.
/// Jeder Test arbeitet in einer eigenen, danach gelöschten Datenbank mit eigenen Rollen.
/// </summary>
public sealed class PgFactAttribute : FactAttribute
{
    public PgFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ITDESK_TEST_PG") != "1")
            Skip = "PostgreSQL-Integrationstest: ITDESK_TEST_PG=1 setzen und tools/dev-postgres starten.";
    }
}

public sealed class PgTestServer : ITestServer
{
    static PgTestServer() => ServerTestEnvironment.Init();

    public string Host => "127.0.0.1";
    public int Port => 55432;
    public int ClientSchema => PgSchema.ClientSchema;
    public IServerProvider Provider => PgProvider.Instance;
    public string Database { get; } = "itdesk_t" + Guid.NewGuid().ToString("N")[..10];
    public string Id => Database[8..];
    public string SuperPassword { get; } = ServerTestEnvironment.ReadEnv("dev-postgres", "POSTGRES_PASSWORD");
    public ServerProfile Setup => new(Host, Port, Database, "postgres", TlsMode.Disable);
    public string Login(string name) => $"t{Id}{name}";

    public async Task<NpgsqlConnection> SuperAsync(string database)
    {
        var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder
        {
            Host = Host, Port = Port, Database = database, Username = "postgres", Password = SuperPassword, Pooling = false,
        }.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    public async Task CreateEmptyDatabaseAsync()
    {
        await using var conn = await SuperAsync("postgres");
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{Database}\"", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<long> CountFoldersAsync(string login, string password, int clientSchema)
    {
        await using var ds = PgBackend.CreateDataSource(this.As(login), password, "Test-Client", clientSchema);
        await using var conn = await ds.OpenConnectionAsync();
        return await PgSchema.ScalarAsync<long>(conn, null, "SELECT count(*) FROM itdesk.folders", default);
    }

    public async Task ExecAsSuperAsync(string sql)
    {
        await using var conn = await SuperAsync(Database);
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var conn = await SuperAsync("postgres");
        await using (var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Database}\" WITH (FORCE)", conn)) await cmd.ExecuteNonQueryAsync();
        var roles = new List<string>();
        await using (var cmd = new NpgsqlCommand("SELECT rolname FROM pg_roles WHERE rolname LIKE @a OR rolname LIKE @b", conn))
        {
            cmd.Parameters.AddWithValue("a", $"t{Id}%");
            cmd.Parameters.AddWithValue("b", $"itd_{Database}%");
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) roles.Add(r.GetString(0));
        }
        // Logins zuerst, dann Gruppen (in umgekehrter Hierarchie).
        foreach (var role in roles.OrderBy(r => r.StartsWith("itd_") ? 1 : 0).ThenBy(r => r.EndsWith("_admin") ? 0 : r.EndsWith("_user") ? 1 : 2))
        {
            await using var cmd = new NpgsqlCommand($"DROP ROLE IF EXISTS \"{role}\"", conn);
            await cmd.ExecuteNonQueryAsync();
        }
        ServerTestEnvironment.CleanCache();
    }
}

public class PgDataSourceTests
{
    private static ITestServer Create() => new PgTestServer();

    [PgFact] public Task Probe_Setup_And_Bootstrap() => ServerScenarios.Probe_Setup_And_Bootstrap(Create);
    [PgFact] public Task NotSetUp_Database_Is_Reported() => ServerScenarios.NotSetUp_Database_Is_Reported(Create);
    [PgFact] public Task Crud_Conflicts_And_Library() => ServerScenarios.Crud_Conflicts_And_Library(Create);
    [PgFact] public Task Users_Roles_PasswordChange_And_Removal_With_KeyRotation() => ServerScenarios.Users_Roles_PasswordChange_And_Removal_With_KeyRotation(Create);
    [PgFact] public Task Old_Client_Sees_Nothing() => ServerScenarios.Old_Client_Sees_Nothing(Create);
    [PgFact] public Task Changes_From_Others_Raise_RemoteChanged() => ServerScenarios.Changes_From_Others_Raise_RemoteChanged(Create);
    [PgFact] public Task Offline_Copy_Writes_And_Reconnect() => ServerScenarios.Offline_Copy_Writes_And_Reconnect(Create);
    [PgFact] public Task Offline_Conflict_Keeps_Copy() => ServerScenarios.Offline_Conflict_Keeps_Copy(Create);
    [PgFact] public Task Folder_Acl_Restricts_Inherits_And_Is_Enforced_By_Server() => ServerScenarios.Folder_Acl_Restricts_Inherits_And_Is_Enforced_By_Server(Create);
    [PgFact] public Task Audit_Log_Filter_And_Paging() => ServerScenarios.Audit_Log_Filter_And_Paging(Create);
    [PgFact] public Task Audit_Chain_Detects_Tampering() => ServerScenarios.Audit_Chain_Detects_Tampering(Create);

    [Fact]
    public void Script_Contains_Only_Password_Hash()
    {
        var sql = PgSetup.GenerateScript("itdesk", "admin.anna", "Sehr-Geheim-123");
        Assert.DoesNotContain("Sehr-Geheim-123", sql);
        Assert.Contains("SCRAM-SHA-256$4096:", sql);
        Assert.Contains("CREATE SCHEMA itdesk", sql);
        Assert.Contains("\"itd_itdesk_admin\"", sql);
    }

    [Fact]
    public void Scram_Verifier_Format()
    {
        var salt = new byte[16];
        var a = Scram.CreateVerifier("pencil", salt);
        Assert.Equal(a, Scram.CreateVerifier("pencil", salt));
        Assert.NotEqual(a, Scram.CreateVerifier("pencil2", salt));
        Assert.Matches(@"^SCRAM-SHA-256\$4096:[A-Za-z0-9+/=]{24}\$[A-Za-z0-9+/=]{44}:[A-Za-z0-9+/=]{44}$", a);
        Assert.NotEqual(Scram.CreateVerifier("pencil"), Scram.CreateVerifier("pencil")); // zufälliges Salt
    }

    [Fact]
    public void Server_Location_Roundtrip()
    {
        var p = new ServerProfile("db01.firma.local", 5433, "itdesk", "anna", TlsMode.Require);
        Assert.True(ServerProfile.TryParse(p.ToLocation(), out var back));
        Assert.Equal(p, back);
        var s = new ServerProfile("sql01", 1433, "itdesk", "anna", TlsMode.VerifyFull, ServerKind.SqlServer);
        Assert.StartsWith("sqlserver://", s.ToLocation());
        Assert.True(ServerProfile.TryParse(s.ToLocation(), out var back2));
        Assert.Equal(s, back2);
        Assert.True(ServerProfile.TryParse("sqlserver://anna@sql01/itdesk", out var noPort));
        Assert.Equal(1433, noPort.Port);
        Assert.False(ServerProfile.TryParse("C:\\daten\\x.itdesk", out _));
        Assert.True(ServerProfile.IsValidLogin("anna.muster"));
        Assert.False(ServerProfile.IsValidLogin("Anna"));
        Assert.False(ServerProfile.IsValidLogin("a\"; DROP"));
    }
}
