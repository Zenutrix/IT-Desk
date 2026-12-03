using ITDesk.Core;
using ITDesk.Data.PostgreSql;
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

public sealed class PgTestServer : IAsyncDisposable
{
    public const string Host = "127.0.0.1";
    public const int Port = 55432;

    // Lokale Kopien (Offline-Cache) der Tests nicht im Benutzerprofil ablegen.
    private static readonly string CacheDir = Path.Combine(Path.GetTempPath(), $"itdesk-test-cache-{Environment.ProcessId}");

    static PgTestServer() => Environment.SetEnvironmentVariable("ITDESK_CACHE_DIR", CacheDir);

    public string Database { get; } = "itdesk_t" + Guid.NewGuid().ToString("N")[..10];
    public string Id => Database[8..];
    public string SuperPassword { get; } = ReadPassword();
    public ServerProfile Setup => new(Host, Port, Database, "postgres", TlsMode.Disable);
    public ServerProfile As(string login) => Setup with { Username = login };
    public string Login(string name) => $"t{Id}{name}";

    private static string ReadPassword()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ITDesk.slnx"))) dir = dir.Parent;
        var env = Path.Combine(dir?.FullName ?? ".", "tools", "dev-postgres", ".env");
        foreach (var line in File.ReadAllLines(env))
            if (line.StartsWith("POSTGRES_PASSWORD=", StringComparison.Ordinal)) return line["POSTGRES_PASSWORD=".Length..].Trim();
        throw new InvalidOperationException("POSTGRES_PASSWORD fehlt in tools/dev-postgres/.env");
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
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(CacheDir, recursive: true); }
        catch (IOException) { /* Tests laufen nacheinander; Rest räumt das Temp-Verzeichnis */ }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>TCP-Weiterleitung zum Testserver, die sich ab- und wieder einschalten lässt (simuliert einen Serverausfall).</summary>
public sealed class TcpProxy : IAsyncDisposable
{
    private readonly List<System.Net.Sockets.TcpClient> _open = [];
    private System.Net.Sockets.TcpListener? _listener;

    public int Port { get; private set; }

    public static TcpProxy Start()
    {
        var proxy = new TcpProxy();
        proxy.Resume();
        return proxy;
    }

    public void Resume()
    {
        _listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, Port);
        _listener.Start();
        Port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
        var listener = _listener;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                System.Net.Sockets.TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch (Exception) { return; }
                var upstream = new System.Net.Sockets.TcpClient();
                try { await upstream.ConnectAsync(PgTestServer.Host, PgTestServer.Port); }
                catch (Exception) { client.Dispose(); continue; }
                lock (_open) _open.AddRange([client, upstream]);
                _ = PumpAsync(client, upstream);
                _ = PumpAsync(upstream, client);
            }
        });
    }

    /// <summary>Server „weg“: keine neuen Verbindungen, bestehende werden getrennt.</summary>
    public void Stop()
    {
        _listener?.Stop();
        _listener = null;
        lock (_open)
        {
            foreach (var c in _open) c.Dispose();
            _open.Clear();
        }
    }

    private static async Task PumpAsync(System.Net.Sockets.TcpClient from, System.Net.Sockets.TcpClient to)
    {
        try { await from.GetStream().CopyToAsync(to.GetStream()); }
        catch (Exception) { /* getrennt */ }
        from.Dispose();
        to.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }
}

public class PgDataSourceTests
{
    private const string AdminPw = "Admin-Passwort-1";

    private static async Task<(PgTestServer Server, string Admin)> SetUpAsync()
    {
        var server = new PgTestServer();
        var admin = server.Login("admin");
        await PgSetup.SetupAsync(server.Setup, server.SuperPassword, admin, AdminPw);
        return (server, admin);
    }

    [PgFact]
    public async Task Probe_Setup_And_Bootstrap()
    {
        await using var server = new PgTestServer();
        var probe = await PgSetup.ProbeAsync(server.Setup, server.SuperPassword);
        Assert.Equal(ServerStatus.DatabaseMissing, probe.Status);
        Assert.True(probe.CanSetUp);

        var admin = server.Login("admin");
        await PgSetup.SetupAsync(server.Setup, server.SuperPassword, admin, AdminPw);
        Assert.Equal(ServerStatus.Ready, (await PgSetup.ProbeAsync(server.Setup, server.SuperPassword)).Status);

        // Einrichtung erneut ausführen ist harmlos (Migrationen schon da).
        await PgSetup.SetupAsync(server.Setup, server.SuperPassword, null, null);

        await Assert.ThrowsAsync<WrongPasswordException>(() => PgDataSource.OpenAsync(server.As(admin), "falsches-passwort"));
        await Assert.ThrowsAsync<DataSourceException>(() => PgDataSource.OpenAsync(server.Setup, server.SuperPassword));

        await using (var ds = await PgDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            Assert.Equal(ServerRole.Admin, ds.Role);
            Assert.False(ds.MustChangePassword);
            Assert.Empty(await ds.GetEntriesAsync());
        }
        // Zweite Anmeldung nutzt den bei der ersten erzeugten Team-Schlüssel.
        await using var again = await PgDataSource.OpenAsync(server.As(admin), AdminPw);
        Assert.Single(await again.GetUsersAsync());
    }

    [PgFact]
    public async Task NotSetUp_Database_Is_Reported()
    {
        await using var server = new PgTestServer();
        await using (var conn = await server.SuperAsync("postgres"))
        await using (var cmd = new NpgsqlCommand($"CREATE DATABASE \"{server.Database}\"", conn))
            await cmd.ExecuteNonQueryAsync();
        Assert.Equal(ServerStatus.NotSetUp, (await PgSetup.ProbeAsync(server.Setup, server.SuperPassword)).Status);
        await Assert.ThrowsAsync<ServerNotSetUpException>(() => PgDataSource.OpenAsync(server.Setup with { Username = "postgres" }, server.SuperPassword));
    }

    [PgFact]
    public async Task Crud_Conflicts_And_Library()
    {
        var (server, admin) = await SetUpAsync();
        await using var _ = server;
        await using var ds = await PgDataSource.OpenAsync(server.As(admin), AdminPw);

        var folder = new Folder { Name = "Kunden" };
        await ds.SaveFolderAsync(folder);
        var sub = new Folder { Name = "Unterordner", ParentId = folder.Id };
        await ds.SaveFolderAsync(sub);
        var entry = new Entry { Name = "Server 1", FolderId = sub.Id, Type = ConnectionType.Ssh, Host = "10.0.0.1", Username = "root" };
        await ds.SaveEntryAsync(entry, PasswordChange.Set("geheim"), PasswordChange.Set("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP"));
        Assert.True(entry.HasPassword);
        Assert.Equal("geheim", await ds.GetPasswordAsync(entry.Id));
        Assert.StartsWith("otpauth://", await ds.GetOtpAsync(entry.Id));

        var loaded = Assert.Single(await ds.GetEntriesAsync());
        Assert.Equal("10.0.0.1", loaded.Host);
        Assert.True(loaded.HasOtp);

        // Veraltete Version → Konflikt, Version des Objekts bleibt unverändert.
        var stale = loaded.Clone();
        loaded.Notes = "neu";
        await ds.SaveEntryAsync(loaded, PasswordChange.Keep);
        var staleVersion = stale.Version;
        await Assert.ThrowsAsync<ConflictException>(() => ds.SaveEntryAsync(stale, PasswordChange.Keep));
        Assert.Equal(staleVersion, stale.Version);
        Assert.Equal("geheim", await ds.GetPasswordAsync(entry.Id));

        // Bibliothek
        var key = new SshKey { Name = "Deploy" };
        await ds.SaveSshKeyAsync(key, new SshKeySecret("-----BEGIN OPENSSH PRIVATE KEY-----\nx\n-----END OPENSSH PRIVATE KEY-----", "pp"));
        Assert.Equal("pp", (await ds.GetSshKeySecretAsync(key.Id))!.Passphrase);
        var set1 = new HighlightSet { Name = "A", IsDefault = true };
        var set2 = new HighlightSet { Name = "B", IsDefault = true };
        await ds.SaveHighlightSetAsync(set1);
        await ds.SaveHighlightSetAsync(set2);
        var sets = await ds.GetHighlightSetsAsync();
        Assert.Single(sets, s => s.IsDefault);
        Assert.True(sets.Single(s => s.Id == set2.Id).IsDefault);

        // Ordner löschen entfernt Unterordner und Sitzungen.
        await ds.DeleteFolderAsync(folder.Id);
        Assert.Empty(await ds.GetFoldersAsync());
        Assert.Empty(await ds.GetEntriesAsync());
        Assert.Null(await ds.GetPasswordAsync(entry.Id));
    }

    [PgFact]
    public async Task Users_Roles_PasswordChange_And_Removal_With_KeyRotation()
    {
        var (server, admin) = await SetUpAsync();
        await using var _ = server;
        await using var adminDs = await PgDataSource.OpenAsync(server.As(admin), AdminPw);
        var entry = new Entry { Name = "Firewall", Type = ConnectionType.Ssh, Host = "fw" };
        await adminDs.SaveEntryAsync(entry, PasswordChange.Set("fw-pass"));

        var anna = server.Login("anna");
        var bert = server.Login("bert");
        await adminDs.CreateUserAsync(anna, "Anna Muster", ServerRole.User, "Start-Anna-1");
        await adminDs.CreateUserAsync(bert, null, ServerRole.ReadOnly, "Start-Bert-1");
        await Assert.ThrowsAsync<DataSourceException>(() => adminDs.CreateUserAsync(anna, null, ServerRole.User, "Noch-ein-PW-1"));
        Assert.Equal(3, (await adminDs.GetUsersAsync()).Count);

        // Anna: Erstanmeldung, muss Passwort ändern, kann bearbeiten.
        await using (var annaDs = await PgDataSource.OpenAsync(server.As(anna), "Start-Anna-1"))
        {
            Assert.True(annaDs.MustChangePassword);
            Assert.Equal(ServerRole.User, annaDs.Role);
            Assert.Equal("fw-pass", await annaDs.GetPasswordAsync(entry.Id));
            await Assert.ThrowsAsync<WrongPasswordException>(() => annaDs.ChangeOwnPasswordAsync("falsch-falsch", "Anna-Eigenes-1"));
            await annaDs.ChangeOwnPasswordAsync("Start-Anna-1", "Anna-Eigenes-1");
            Assert.False(annaDs.MustChangePassword);
            await annaDs.SaveFolderAsync(new Folder { Name = "Von Anna" }); // neue Verbindung mit neuem Passwort
            await Assert.ThrowsAsync<DataSourceException>(() => annaDs.GetUsersAsync());
        }
        await Assert.ThrowsAsync<WrongPasswordException>(() => PgDataSource.OpenAsync(server.As(anna), "Start-Anna-1"));

        // Bert: nur lesen – Client und Server verweigern Schreiben.
        await using var bertDs = await PgDataSource.OpenAsync(server.As(bert), "Start-Bert-1");
        Assert.Equal(ServerRole.ReadOnly, bertDs.Role);
        Assert.Equal("fw-pass", await bertDs.GetPasswordAsync(entry.Id));
        await Assert.ThrowsAsync<DataSourceException>(() => bertDs.SaveFolderAsync(new Folder { Name = "x" }));

        // Rolle ändern wirkt beim nächsten Abgleich (in der App sofort per Benachrichtigung).
        await adminDs.SetUserRoleAsync(bert, ServerRole.User);
        await bertDs.SyncNowAsync();
        Assert.Single(await bertDs.GetEntriesAsync());
        Assert.Equal(ServerRole.User, bertDs.Role);
        await bertDs.SaveFolderAsync(new Folder { Name = "Von Bert" });

        // Letzter Admin darf sich nicht herabstufen.
        await Assert.ThrowsAsync<DataSourceException>(() => adminDs.SetUserRoleAsync(admin, ServerRole.User));

        // Anna entfernen → Schlüsselwechsel; Admin und Bert (offene Sitzung) lesen weiter, Anna kommt nicht mehr rein.
        await adminDs.RemoveUserAsync(anna);
        await bertDs.SyncNowAsync();
        Assert.Equal("fw-pass", await adminDs.GetPasswordAsync(entry.Id));
        Assert.Equal("fw-pass", await bertDs.GetPasswordAsync(entry.Id));
        Assert.Equal(2, (await bertDs.GetFoldersAsync()).Count); // „Von Anna“ + „Von Bert“ nach Neuverschlüsselung lesbar
        await Assert.ThrowsAnyAsync<Exception>(() => PgDataSource.OpenAsync(server.As(anna), "Anna-Eigenes-1"));

        // Passwort zurücksetzen: Bert bekommt neue Schlüssel und muss wieder ändern.
        await adminDs.ResetUserPasswordAsync(bert, "Reset-Bert-12");
        await using var bert2 = await PgDataSource.OpenAsync(server.As(bert), "Reset-Bert-12");
        Assert.True(bert2.MustChangePassword);
        Assert.Equal("fw-pass", await bert2.GetPasswordAsync(entry.Id));
    }

    [PgFact]
    public async Task Old_Client_Sees_Nothing()
    {
        var (server, admin) = await SetUpAsync();
        await using var _ = server;
        await using (var ds = await PgDataSource.OpenAsync(server.As(admin), AdminPw))
            await ds.SaveFolderAsync(new Folder { Name = "Daten" });

        await using var old = server.As(admin).CreateDataSource(AdminPw, "alter Client", clientSchema: 0);
        await using var conn = await old.OpenConnectionAsync();
        Assert.Equal(0L, await PgSchema.ScalarAsync<long>(conn, null, "SELECT count(*) FROM itdesk.folders", default));
        await using var cur = server.As(admin).CreateDataSource(AdminPw, "aktueller Client");
        await using var conn2 = await cur.OpenConnectionAsync();
        Assert.Equal(1L, await PgSchema.ScalarAsync<long>(conn2, null, "SELECT count(*) FROM itdesk.folders", default));
    }

    [PgFact]
    public async Task Changes_From_Others_Raise_RemoteChanged()
    {
        var (server, admin) = await SetUpAsync();
        await using var _ = server;
        await using var a = await PgDataSource.OpenAsync(server.As(admin), AdminPw);
        await using var b = await PgDataSource.OpenAsync(server.As(admin), AdminPw);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownChanges = 0;
        a.RemoteChanged += () => tcs.TrySetResult();
        b.RemoteChanged += () => Interlocked.Increment(ref ownChanges);
        await Task.Delay(500); // Listener verbunden

        await b.SaveFolderAsync(new Folder { Name = "Neu" });
        var done = await Task.WhenAny(tcs.Task, Task.Delay(5000));
        Assert.Same(tcs.Task, done);
        await Task.Delay(600);
        Assert.Equal(0, ownChanges); // eigene Änderungen lösen kein Neuladen aus
    }

    [PgFact]
    public async Task Offline_Copy_Writes_And_Reconnect()
    {
        var (server, admin) = await SetUpAsync();
        await using var _ = server;
        await using var proxy = TcpProxy.Start();
        var profile = server.As(admin) with { Port = proxy.Port };

        var folder = new Folder { Name = "Kunden" };
        var entry = new Entry { Name = "Router", FolderId = folder.Id, Type = ConnectionType.Ssh, Host = "10.0.0.1" };
        await using (var online = await PgDataSource.OpenAsync(profile, AdminPw))
        {
            await online.SaveFolderAsync(folder);
            await online.SaveEntryAsync(entry, PasswordChange.Set("router-pw"));
            Assert.Equal(0, online.PendingChanges);
        }

        // Server weg: die lokale Kopie öffnet mit demselben Passwort.
        proxy.Stop();
        await Assert.ThrowsAsync<WrongPasswordException>(() => PgDataSource.OpenAsync(profile, "falsches-passwort"));
        await using var off = await PgDataSource.OpenAsync(profile, AdminPw);
        Assert.Equal(DataSourceState.Offline, off.State);
        Assert.Equal("router-pw", await off.GetPasswordAsync(entry.Id));

        var loaded = Assert.Single(await off.GetEntriesAsync());
        loaded.Notes = "offline geändert";
        await off.SaveEntryAsync(loaded, PasswordChange.Set("neues-pw"));
        var newFolder = new Folder { Name = "Offline angelegt" };
        await off.SaveFolderAsync(newFolder);
        var temp = new Folder { Name = "Nur kurz" };
        await off.SaveFolderAsync(temp);
        await off.DeleteFolderAsync(temp.Id); // nie übertragen → einfach weg
        Assert.Equal(2, off.PendingChanges);
        Assert.Equal(2, (await off.GetFoldersAsync()).Count);

        // Server wieder da → Abgleich überträgt alles.
        proxy.Resume();
        await off.SyncNowAsync();
        Assert.Equal(DataSourceState.Online, off.State);
        Assert.Equal(0, off.PendingChanges);

        // Kontrolle mit einem zweiten Client (direkt, eigene lokale Kopie).
        await using var check = await PgDataSource.OpenAsync(server.As(admin), AdminPw);
        Assert.Equal("offline geändert", Assert.Single(await check.GetEntriesAsync()).Notes);
        Assert.Equal("neues-pw", await check.GetPasswordAsync(entry.Id));
        Assert.Equal(["Kunden", "Offline angelegt"], (await check.GetFoldersAsync()).Select(f => f.Name).Order());

        // Änderung des zweiten Clients kommt beim nächsten Abgleich an; Löschen wird übertragen.
        await check.DeleteFolderAsync(folder.Id);
        await off.SyncNowAsync();
        Assert.Empty(await off.GetEntriesAsync());
        Assert.Equal("Offline angelegt", Assert.Single(await off.GetFoldersAsync()).Name);
    }

    [PgFact]
    public async Task Offline_Conflict_Keeps_Copy()
    {
        var (server, admin) = await SetUpAsync();
        await using var _ = server;
        await using var proxy = TcpProxy.Start();
        await using var a = await PgDataSource.OpenAsync(server.As(admin) with { Port = proxy.Port }, AdminPw);
        await using var b = await PgDataSource.OpenAsync(server.As(admin), AdminPw);
        var notices = new List<string>();
        a.Notice += n => { lock (notices) notices.Add(n); };

        var entry = new Entry { Name = "Firewall", Type = ConnectionType.Ssh, Host = "fw" };
        await a.SaveEntryAsync(entry, PasswordChange.Set("fw-pw"));
        var folder = new Folder { Name = "Alt" };
        await a.SaveFolderAsync(folder);
        await b.SyncNowAsync();

        // A verliert die Verbindung und ändert offline; B ändert gleichzeitig online.
        proxy.Stop();
        var mine = Assert.Single(await a.GetEntriesAsync());
        mine.Notes = "von A";
        await a.SaveEntryAsync(mine, PasswordChange.Keep);
        Assert.Equal(DataSourceState.Offline, a.State);
        var myFolder = Assert.Single(await a.GetFoldersAsync());
        myFolder.Name = "Von A umbenannt";
        await a.SaveFolderAsync(myFolder);

        var theirs = Assert.Single(await b.GetEntriesAsync());
        theirs.Notes = "von B";
        await b.SaveEntryAsync(theirs, PasswordChange.Keep);
        var theirFolder = Assert.Single(await b.GetFoldersAsync());
        theirFolder.Name = "Von B umbenannt";
        await b.SaveFolderAsync(theirFolder);

        proxy.Resume();
        await a.SyncNowAsync();
        Assert.Equal(0, a.PendingChanges);

        // Sitzung: Server-Fassung bleibt, die eigene liegt als Kopie daneben (mit Passwort). Ordner: Server gewinnt.
        var entries = await a.GetEntriesAsync();
        Assert.Equal(2, entries.Count);
        Assert.Equal("von B", entries.Single(e => e.Id == entry.Id).Notes);
        var copy = entries.Single(e => e.Id != entry.Id);
        Assert.Contains("Konflikt", copy.Name);
        Assert.Equal("von A", copy.Notes);
        Assert.Equal("fw-pw", await a.GetPasswordAsync(copy.Id));
        Assert.Equal("Von B umbenannt", Assert.Single(await a.GetFoldersAsync()).Name);
        lock (notices) Assert.Equal(2, notices.Count);

        await b.SyncNowAsync();
        Assert.Equal(2, (await b.GetEntriesAsync()).Count);
    }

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
        Assert.False(ServerProfile.TryParse("C:\\daten\\x.itdesk", out _));
        Assert.True(ServerProfile.IsValidLogin("anna.muster"));
        Assert.False(ServerProfile.IsValidLogin("Anna"));
        Assert.False(ServerProfile.IsValidLogin("a\"; DROP"));
    }
}
