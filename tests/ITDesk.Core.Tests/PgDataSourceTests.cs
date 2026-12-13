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
    // Standard: tools/dev-postgres. Gegen einen anderen Server (z. B. einen mit itdesk-server-setup.sh
    // eingerichteten) über ITDESK_TEST_PG_PORT, ITDESK_TEST_PG_PASSWORD und ITDESK_TEST_PG_TLS=require.
    public int Port { get; } = int.TryParse(Environment.GetEnvironmentVariable("ITDESK_TEST_PG_PORT"), out var p) ? p : 55432;
    public int ClientSchema => PgSchema.ClientSchema;
    public IServerProvider Provider => PgProvider.Instance;
    public string Database { get; } = "itdesk_t" + Guid.NewGuid().ToString("N")[..10];
    public string Id => Database[8..];
    public string SuperPassword { get; } = Environment.GetEnvironmentVariable("ITDESK_TEST_PG_PASSWORD") is { Length: > 0 } pw
        ? pw : ServerTestEnvironment.ReadEnv("dev-postgres", "POSTGRES_PASSWORD");
    public ServerProfile Setup => new(Host, Port, Database, "postgres",
        Environment.GetEnvironmentVariable("ITDESK_TEST_PG_TLS") == "require" ? TlsMode.Require : TlsMode.Disable);
    private readonly System.Collections.Concurrent.ConcurrentBag<string> _logins = [];
    public string Login(string name)
    {
        var login = $"t{Id}{name}";
        _logins.Add(login);
        return login;
    }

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
        await using var ds = PgBackend.CreateDataSource(this.As(login), ITDesk.Crypto.DbCredential.Derive(password, login), "Test-Client", clientSchema);
        await using var conn = await ds.OpenConnectionAsync();
        return await PgSchema.ScalarAsync<long>(conn, null, "SELECT count(*) FROM itdesk.folders", default);
    }

    public Task SetUpSchemaAsync(int upToVersion) =>
        ITDesk.Data.PostgreSql.PgSetup.SetupAsync(Setup, SuperPassword, null, null, upToVersion: upToVersion);

    public async Task<System.Data.Common.DbConnection> OpenSuperAsync() => await SuperAsync(Database);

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
        ServerTestEnvironment.CleanCache(this, _logins);
    }
}

public class PgDataSourceTests
{
    private static ITestServer Create() => new PgTestServer();

    [PgFact] public Task Probe_Setup_And_Bootstrap() => ServerScenarios.Probe_Setup_And_Bootstrap(Create);
    [PgFact] public Task NotSetUp_Database_Is_Reported() => ServerScenarios.NotSetUp_Database_Is_Reported(Create);
    [PgFact] public Task Skipped_Schema_Updates_Are_Applied_Step_By_Step() => ServerScenarios.Skipped_Schema_Updates_Are_Applied_Step_By_Step(Create);
    [PgFact] public Task Older_Program_Never_Changes_A_Newer_Schema() => ServerScenarios.Older_Program_Never_Changes_A_Newer_Schema(Create);
    [PgFact] public Task Outdated_Schema_Is_Reported_With_Changes() => ServerScenarios.Outdated_Schema_Is_Reported_With_Changes(Create);
    [PgFact] public Task Crud_Conflicts_And_Library() => ServerScenarios.Crud_Conflicts_And_Library(Create);
    [PgFact] public Task Users_Roles_PasswordChange_And_Removal_With_KeyRotation() => ServerScenarios.Users_Roles_PasswordChange_And_Removal_With_KeyRotation(Create);
    [PgFact] public Task Old_Client_Sees_Nothing() => ServerScenarios.Old_Client_Sees_Nothing(Create);
    [PgFact] public Task Changes_From_Others_Raise_RemoteChanged() => ServerScenarios.Changes_From_Others_Raise_RemoteChanged(Create);
    [PgFact] public Task Offline_Copy_Writes_And_Reconnect() => ServerScenarios.Offline_Copy_Writes_And_Reconnect(Create);
    [PgFact] public Task Work_Offline_On_Request_And_Reconnect() => ServerScenarios.Work_Offline_On_Request_And_Reconnect(Create);
    [PgFact] public Task Outdated_Client_Opens_Copy_ReadOnly() => ServerScenarios.Outdated_Client_Opens_Copy_ReadOnly(Create);
    [PgFact] public Task Attachments_Roundtrip() => ServerScenarios.Attachments_Roundtrip(Create);
    [PgFact] public Task Offline_Conflict_Keeps_Copy() => ServerScenarios.Offline_Conflict_Keeps_Copy(Create);
    [PgFact] public Task Offline_Copy_Expires_After_Policy_Days() => ServerScenarios.Offline_Copy_Expires_After_Policy_Days(Create);
    [PgFact] public Task Offline_Expiry_Keeps_Unsent_Changes() => ServerScenarios.Offline_Expiry_Keeps_Unsent_Changes(Create);
    [PgFact] public Task Password_Manager_Sync_Needs_Team_Policy() => ServerScenarios.Password_Manager_Sync_Needs_Team_Policy(Create);
    [PgFact] public Task Backup_Service_Problems_Reach_All_Users() => ServerScenarios.Backup_Service_Problems_Reach_All_Users(Create);
    [PgFact] public Task Backups_Need_Admin_And_Connection_And_Alert_Other_Admins() => ServerScenarios.Backups_Need_Admin_And_Connection_And_Alert_Other_Admins(Create);
    [PgFact] public Task Offline_Edit_And_Delete_Never_Lose_Work() => ServerScenarios.Offline_Edit_And_Delete_Never_Lose_Work(Create);
    [PgFact] public Task Folder_Acl_Restricts_Inherits_And_Is_Enforced_By_Server() => ServerScenarios.Folder_Acl_Restricts_Inherits_And_Is_Enforced_By_Server(Create);
    [PgFact] public Task Folder_Acl_Groups_Grant_Access_And_Are_Enforced_By_Server() => ServerScenarios.Folder_Acl_Groups_Grant_Access_And_Are_Enforced_By_Server(Create);
    [PgFact] public Task Audit_Log_Filter_And_Paging() => ServerScenarios.Audit_Log_Filter_And_Paging(Create);
    [PgFact] public Task Connections_Are_Logged_Per_User_In_The_Chain() => ServerScenarios.Connections_Are_Logged_Per_User_In_The_Chain(Create);
    [PgFact] public Task Backup_Restores_Into_Empty_Server() => ServerScenarios.Backup_Restores_Into_Empty_Server(Create);
    [PgFact] public Task Deferred_Sync_Sends_Everything_At_Once() => ServerScenarios.Deferred_Sync_Sends_Everything_At_Once(Create);
    [PgFact] public Task Ten_Thousand_Entries_Restore_And_Load() => ServerScenarios.Ten_Thousand_Entries_Restore_And_Load(Create);
    [PgFact] public Task Audit_Chain_Detects_Tampering() => ServerScenarios.Audit_Chain_Detects_Tampering(Create);
    [PgFact] public Task Legacy_Login_Only_With_Consent_And_Never_After_Migration() => ServerScenarios.Legacy_Login_Only_With_Consent_And_Never_After_Migration(Create);
    [PgFact] public Task Removed_User_Delivered_By_Server_Blocks_Rotation() => ServerScenarios.Removed_User_Delivered_By_Server_Blocks_Rotation(Create);
    [PgFact] public Task Key_Chain_And_Key_Proofs_Stop_Substituted_Keys() => ServerScenarios.Key_Chain_And_Key_Proofs_Stop_Substituted_Keys(Create);
    [PgFact] public Task Setup_Creates_Admin_Log_And_Signed_Chain() => ServerScenarios.Setup_Creates_Admin_Log_And_Signed_Chain(Create);
    [PgFact] public Task Tampered_Admin_Log_Is_Rejected() => ServerScenarios.Tampered_Admin_Log_Is_Rejected(Create);
    [PgFact] public Task Schema4_Database_Gets_Admin_Log_On_First_Admin_Login() => ServerScenarios.Schema4_Database_Gets_Admin_Log_On_First_Admin_Login(Create);
    [PgFact] public Task Removed_User_Cannot_Smuggle_Key_With_Old_Proof() => ServerScenarios.Removed_User_Cannot_Smuggle_Key_With_Old_Proof(Create);
    [PgFact] public Task Promotion_Needs_Fingerprint_And_Causes_No_False_Alarm() => ServerScenarios.Promotion_Needs_Fingerprint_And_Causes_No_False_Alarm(Create);
    [PgFact] public Task Unconfirmed_Admin_Cannot_Sign() => ServerScenarios.Unconfirmed_Admin_Cannot_Sign(Create);
    [PgFact] public Task Admin_Password_Reset_Drops_Confirmation() => ServerScenarios.Admin_Password_Reset_Drops_Confirmation(Create);
    [PgFact] public Task Ssh_Key_Bound_To_Folder_Follows_Folder_Acl() => ServerScenarios.Ssh_Key_Bound_To_Folder_Follows_Folder_Acl(Create);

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
