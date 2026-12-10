using ITDesk.Data.Server;

namespace ITDesk.Core.Tests;

/// <summary>Umstieg auf die quantensicheren Hybridverfahren gegen echte Server (PostgreSQL und SQL Server).</summary>
public static class PostQuantumScenarios
{
    private const string AdminPw = ServerScenarios.AdminPw;

    private static async Task<(ITestServer Server, string Admin)> SetUpAsync(Func<ITestServer> create)
    {
        var server = create();
        var admin = server.Login("admin");
        await server.Provider.SetupAsync(server.Setup, server.SuperPassword, admin, AdminPw);
        return (server, admin);
    }

    private static async Task<IReadOnlyDictionary<string, bool>> PqStateAsync(ITestServer server, string admin)
    {
        await using var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        return (await ds.GetUsersAsync()).ToDictionary(u => u.Login, u => u.PostQuantum);
    }

    public static async Task New_Database_Is_PostQuantum_From_Start(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var anna = server.Login("anna");
        await using (var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            await ds.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
            var users = await ds.GetUsersAsync();
            Assert.All(users, u => Assert.True(u.PostQuantum));
            Assert.Empty(ds.TakeNotices());
        }
        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"))
        {
            await annaDs.ChangeOwnPasswordAsync("Start-Anna-1", "Anna-Eigenes-1");
            await annaDs.SaveFolderAsync(new Folder { Name = "Von Anna" });
        }
        // Schlüsselwechsel (Benutzer entfernen) bleibt hybrid.
        var bert = server.Login("bert");
        await using (var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            await ds.CreateUserAsync(bert, null, ServerRole.ReadOnly, "Start-Bert-1");
            await ds.RemoveUserAsync(bert);
            Assert.All(await ds.GetUsersAsync(), u => Assert.True(u.PostQuantum));
        }
        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Anna-Eigenes-1"))
            Assert.Single(await annaDs.GetFoldersAsync());
    }

    public static async Task Old_Accounts_Migrate_And_Key_Is_Rotated_Once_All_Are_Hybrid(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var anna = server.Login("anna");
        var bert = server.Login("bert");
        var entry = new Entry { Name = "Firewall", Type = ConnectionType.Ssh, Host = "fw" };

        // Stand vor der Umstellung: Datenquelle, Benutzer und Signaturschlüssel wie mit einer älteren IT-Desk-Version.
        ServerDataSource.LegacyClientForTests.Value = true;
        await using (var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            await ds.SaveEntryAsync(entry, PasswordChange.Set("fw-pass"));
            await ds.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
            await ds.CreateUserAsync(bert, null, ServerRole.ReadOnly, "Start-Bert-1");
        }
        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"))
            await annaDs.ChangeOwnPasswordAsync("Start-Anna-1", "Anna-Eigenes-1");
        Assert.All(await PqStateAsync(server, admin), p => Assert.False(p.Value));

        ServerDataSource.LegacyClientForTests.Value = false;

        // Anna meldet sich mit der neuen Version an: bekommt ML-KEM und hybriden Signaturschlüssel, ihr Team-Schlüssel ist
        // aber noch klassisch verpackt (das macht ein Administrator).
        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Anna-Eigenes-1"))
            Assert.Equal("fw-pass", await annaDs.GetPasswordAsync(entry.Id));

        // Anmeldung des Administrators (bei dieser Abfrage): eigener Wechsel im Log, Anna und er selbst hybrid,
        // Bert (noch nicht angemeldet) klassisch – also noch kein Schlüsselwechsel.
        var state = await PqStateAsync(server, admin);
        Assert.True(state[admin]);
        Assert.True(state[anna]);
        Assert.False(state[bert]);

        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Anna-Eigenes-1"))
        {
            Assert.Equal("fw-pass", await annaDs.GetPasswordAsync(entry.Id));
            await annaDs.SaveFolderAsync(new Folder { Name = "Nach dem Umstieg" });
        }

        // Bert meldet sich an (Erstanmeldung mit Startpasswort) und bekommt seine Schlüssel.
        await using (var bertDs = await ServerDataSource.OpenAsync(server.As(bert), "Start-Bert-1"))
            Assert.Equal("fw-pass", await bertDs.GetPasswordAsync(entry.Id));

        // Nächste Admin-Anmeldung: Bert wird übernommen, alle sind hybrid → einmaliger Schlüsselwechsel mit Hinweis.
        await using (var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            Assert.Contains(ds.TakeNotices(), n => n.Contains("quantensichere Schlüssel", StringComparison.Ordinal));
            Assert.All(await ds.GetUsersAsync(), u => Assert.True(u.PostQuantum));
            Assert.Equal("fw-pass", await ds.GetPasswordAsync(entry.Id));
        }
        // Kein zweiter Wechsel bei der nächsten Anmeldung.
        await using (var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
            Assert.Empty(ds.TakeNotices());

        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Anna-Eigenes-1"))
        {
            Assert.Equal("fw-pass", await annaDs.GetPasswordAsync(entry.Id));
            Assert.Single(await annaDs.GetFoldersAsync());
        }
        await using (var bertDs = await ServerDataSource.OpenAsync(server.As(bert), "Start-Bert-1"))
            Assert.Equal("fw-pass", await bertDs.GetPasswordAsync(entry.Id));

        // Downgrade: Der Datenbankbetreiber entfernt Berts ML-KEM-Schlüssel (z. B. aus einer alten Sicherung).
        await server.ExecAsSuperAsync($"UPDATE itdesk.users SET kem_key = NULL, kem_private = NULL, kem_attest = NULL WHERE login = '{bert}'");
        // Bert merkt es selbst …
        await Assert.ThrowsAsync<TeamKeyChangedException>(() => ServerDataSource.OpenAsync(server.As(bert), "Start-Bert-1"));
        // … und der Administrator verpackt für ihn nicht klassisch.
        await using (var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            var ex = await Assert.ThrowsAsync<DataSourceException>(() => ds.RotateKeyAsync());
            Assert.Contains(bert, ex.Message);
            // Zurücksetzen erzeugt wieder vollständige, bestätigte Schlüssel; danach klappt der Wechsel.
            await ds.ResetUserPasswordAsync(bert, "Neu-Bert-12");
            await ds.RotateKeyAsync();
            Assert.All(await ds.GetUsersAsync(), u => Assert.True(u.PostQuantum));
        }
    }

    public static async Task Stripped_PQ_Proof_Or_Foreign_Kem_Key_Is_Not_Accepted(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var anna = server.Login("anna");
        var eve = server.Login("eve");
        await using (var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            await ds.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
            await ds.CreateUserAsync(eve, null, ServerRole.User, "Start-Eve-12");
        }
        // Betreiber setzt bei Anna Eves ML-KEM-Schlüssel ein: Annas eigene Anmeldung schlägt Alarm …
        await server.ExecAsSuperAsync($"UPDATE itdesk.users SET kem_key = (SELECT kem_key FROM itdesk.users WHERE login = '{eve}') WHERE login = '{anna}'");
        await Assert.ThrowsAsync<InvalidDataSourceException>(() => ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"));
        // … und der Administrator verpackt beim Wechsel nichts für einen unbestätigten Schlüssel.
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        var ex = await Assert.ThrowsAsync<DataSourceException>(() => adminDs.RotateKeyAsync());
        Assert.Contains(anna, ex.Message);
    }
}
