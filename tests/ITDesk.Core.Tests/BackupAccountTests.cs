using ITDesk.BackupService;
using ITDesk.Data.Server;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace ITDesk.Core.Tests;

/// <summary>
/// Eigenes Sicherungskonto des Backup-Dienstes: Der Assistent legt es einmalig mit dem Admin-Konto an (das nicht gespeichert
/// wird). Es darf genau das, was eine Sicherung braucht – lesen bzw. sichern und das Ergebnis melden –, aber nichts ändern.
/// Die Kontonamen sind je Test eindeutig und werden danach entfernt (Rollen und Logins gelten serverweit).
/// </summary>
public sealed class BackupAccountTests
{
    private static string UniqueName() => "itdesk_bk_" + Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public void Admin_accounts_are_refused_for_jobs()
    {
        foreach (var admin in new[] { "postgres", "Postgres", "sa", "SA" })
        {
            var job = new BackupJob { Name = "Nachts", Database = "itdesk", User = admin, Targets = [new() { Path = "/tmp/x" }] };
            Assert.Contains(job.Validate(), p => p.Contains("Sicherungskonto", StringComparison.Ordinal));
        }
        var own = new BackupJob { Name = "Nachts", Database = "itdesk", User = "itdesk_backup", Targets = [new() { Path = "/tmp/x" }] };
        Assert.DoesNotContain(own.Validate(), p => p.Contains("Sicherungskonto", StringComparison.Ordinal));
    }

    [Fact]
    public void Generated_passwords_are_long_and_mixed()
    {
        var a = BackupAccount.NewPassword();
        var b = BackupAccount.NewPassword();
        Assert.NotEqual(a, b);
        Assert.True(a.Length >= 32);
        Assert.Contains(a, char.IsUpper);
        Assert.Contains(a, char.IsLower);
        Assert.Contains(a, char.IsDigit);
        Assert.All(a, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c == '-'));
    }

    [Theory]
    [InlineData("itdesk_backup", true)]
    [InlineData("backup2", true)]
    [InlineData("Itdesk", false)]
    [InlineData("a", false)]
    [InlineData("x; DROP ROLE postgres", false)]
    [InlineData("postgres", false)]
    [InlineData("sa", false)]
    public void Account_names_are_checked(string name, bool ok) => Assert.Equal(ok, BackupAccount.IsValidName(name));

    [PgFact]
    public async Task PostgreSql_account_can_dump_and_report_but_not_change_data()
    {
        var server = new PgTestServer();
        await using var _ = server;
        await server.Provider.SetupAsync(server.Setup, server.SuperPassword, server.Login("admin"), ServerScenarios.AdminPw);
        var name = UniqueName();
        try
        {
            var request = new AccountRequest(DatabaseKind.PostgreSql, server.Host, server.Port, server.Database, "postgres", server.SuperPassword, true, name);
            var created = await BackupAccount.CreateAsync(request, default);
            Assert.True(created.Ok, created.Message);
            Assert.Equal(name, created.User);

            await using (var conn = await OpenPgAsync(server, name, created.Password))
            {
                // So liest pg_dump: Zeilensicherheit aus – ohne BYPASSRLS bricht das mit einem Fehler ab.
                await ExecAsync(conn, "SET row_security = off");
                // Sieht genauso viel wie der Superuser – auch in Tabellen mit Zeilensicherheit.
                await using (var super = await server.OpenSuperAsync())
                {
                    long total = 0;
                    foreach (var table in new[] { "users", "vault", "admin_log", "key_chain", "schema_info", "folders" })
                    {
                        var expected = await ScalarAsync(super, $"SELECT count(*) FROM itdesk.{table}");
                        Assert.Equal(expected, await ScalarAsync(conn, $"SELECT count(*) FROM itdesk.{table}"));
                        total += expected;
                    }
                    Assert.True(total > 0);
                }
                await ExecAsync(conn, "SELECT count(*) FROM itdesk.entries");
                await BackupStatusReport.WriteAsync(conn, "test01", BackupProblem.None, 0, DateTimeOffset.UtcNow, null);
                // Ändern darf es nichts.
                await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(conn, "DELETE FROM itdesk.entries"));
                await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(conn, "UPDATE itdesk.vault SET data = data"));
            }

            var check = await BackupAccount.CheckAsync(Job(DatabaseKind.PostgreSql, server.Host, server.Port, server.Database, name, created.Password), default);
            Assert.Equal(CheckLevel.Ok, check.Items.Single(i => i.Key == "connect").Level);
            Assert.Equal(CheckLevel.Ok, check.Items.Single(i => i.Key == "read").Level);
            Assert.Equal(CheckLevel.Ok, check.Items.Single(i => i.Key == "report").Level);
            Assert.DoesNotContain(check.Items, i => i.Key == "admin");

            // Nochmal anlegen setzt ein neues Kennwort; das alte gilt nicht mehr.
            var again = await BackupAccount.CreateAsync(request, default);
            Assert.True(again.Ok, again.Message);
            Assert.NotEqual(created.Password, again.Password);
            await Assert.ThrowsAnyAsync<Exception>(async () => { await using var c = await OpenPgAsync(server, name, created.Password); });
            await using (var c = await OpenPgAsync(server, name, again.Password)) { }

            // Ein vorhandenes fremdes Konto (etwa ein Teammitglied) wird nie umgebaut oder bekommt ein neues Kennwort.
            var other = UniqueName();
            await using (var super = await server.OpenSuperAsync())
                await ExecAsync(super, $"CREATE ROLE {other} LOGIN PASSWORD 'Fremd-Kennwort-1'");
            try
            {
                var hijack = await BackupAccount.CreateAsync(request with { AccountName = other }, default);
                Assert.False(hijack.Ok);
                Assert.Contains("gibt es schon", hijack.Message, StringComparison.Ordinal);
                // Kennwort unverändert (Anmeldung an „postgres“: Auf die IT-Desk-Datenbank darf die Rolle ohnehin nicht).
                await using (var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder
                {
                    Host = server.Host, Port = server.Port, Database = "postgres", Username = other, Password = "Fremd-Kennwort-1", Pooling = false,
                }.ConnectionString))
                    await c.OpenAsync();
                await using var super = await server.OpenSuperAsync();
                Assert.Equal(0, await ScalarAsync(super, $"SELECT count(*) FROM pg_roles WHERE rolname = '{other}' AND rolbypassrls"));
            }
            finally
            {
                await using var super = await server.OpenSuperAsync();
                await ExecAsync(super, $"DROP ROLE IF EXISTS {other}");
            }

            // Das Admin-Konto fällt in der Prüfung auf, falsches Kennwort als Problem.
            var asAdmin = await BackupAccount.CheckAsync(Job(DatabaseKind.PostgreSql, server.Host, server.Port, server.Database, "postgres", server.SuperPassword), default);
            Assert.Equal(CheckLevel.Warning, asAdmin.Items.Single(i => i.Key == "admin").Level);
            var wrong = await BackupAccount.CheckAsync(Job(DatabaseKind.PostgreSql, server.Host, server.Port, server.Database, name, "falsch"), default);
            Assert.Equal(CheckLevel.Problem, wrong.Items.Single(i => i.Key == "connect").Level);
            Assert.False(wrong.Ok);

            // Falsches Admin-Kennwort: verständliche Meldung, kein Konto.
            var refused = await BackupAccount.CreateAsync(request with { AdminPassword = "falsch" }, default);
            Assert.False(refused.Ok);
            Assert.Equal("", refused.Password);
        }
        finally
        {
            await using var super = await server.OpenSuperAsync();
            await ExecAsync(super, $"DROP OWNED BY {name}; DROP ROLE IF EXISTS {name}");
        }
    }

    [SqlFact]
    public async Task SqlServer_account_can_back_up_and_report_but_not_read_or_change_data()
    {
        var server = new SqlTestServer();
        await using var _ = server;
        await server.Provider.SetupAsync(server.Setup, server.SuperPassword, server.Login("admin"), ServerScenarios.AdminPw);
        var name = UniqueName();
        var bak = $"/tmp/{name}.bak";
        try
        {
            var request = new AccountRequest(DatabaseKind.SqlServer, server.Host, server.Port, server.Database, "sa", server.SuperPassword, true, name);
            var created = await BackupAccount.CreateAsync(request, default);
            Assert.True(created.Ok, created.Message);

            await using (var conn = OpenSql(server, name, created.Password, server.Database))
            {
                await conn.OpenAsync();
                // Sichern darf es (die Datei entfernt das finally wieder).
                await ExecAsync(conn, $"BACKUP DATABASE [{server.Database}] TO DISK = N'{bak}' WITH COPY_ONLY");
                await BackupStatusReport.WriteAsync(conn, "test01", BackupProblem.None, 0, DateTimeOffset.UtcNow, null);
                // Lesen und ändern nicht.
                await Assert.ThrowsAsync<SqlException>(() => ExecAsync(conn, "SELECT count(*) FROM itdesk.entries"));
                await Assert.ThrowsAsync<SqlException>(() => ExecAsync(conn, "DELETE FROM itdesk.entries"));
            }

            var check = await BackupAccount.CheckAsync(Job(DatabaseKind.SqlServer, server.Host, server.Port, server.Database, name, created.Password), default);
            Assert.Equal(CheckLevel.Ok, check.Items.Single(i => i.Key == "connect").Level);
            Assert.Equal(CheckLevel.Ok, check.Items.Single(i => i.Key == "read").Level);
            Assert.Equal(CheckLevel.Ok, check.Items.Single(i => i.Key == "report").Level);
            Assert.DoesNotContain(check.Items, i => i.Key == "admin");

            var again = await BackupAccount.CreateAsync(request, default);
            Assert.True(again.Ok, again.Message);
            await Assert.ThrowsAnyAsync<Exception>(async () => { await using var c = OpenSql(server, name, created.Password, "master"); await c.OpenAsync(); });

            // Ein vorhandener fremder Login wird nie umgebaut oder bekommt ein neues Kennwort.
            var other = UniqueName();
            await using (var super = await server.OpenSuperAsync())
                await ExecAsync(super, $"CREATE LOGIN [{other}] WITH PASSWORD = N'Fremd-Kennwort-1x', CHECK_POLICY = OFF");
            try
            {
                var hijack = await BackupAccount.CreateAsync(request with { AccountName = other }, default);
                Assert.False(hijack.Ok);
                Assert.Contains("gibt es schon", hijack.Message, StringComparison.Ordinal);
                await using var c = OpenSql(server, other, "Fremd-Kennwort-1x", "master");
                await c.OpenAsync();
            }
            finally
            {
                await using var super = await server.OpenSuperAsync();
                await ExecAsync(super, $"IF SUSER_ID(N'{other}') IS NOT NULL DROP LOGIN [{other}]");
            }

            var asAdmin = await BackupAccount.CheckAsync(Job(DatabaseKind.SqlServer, server.Host, server.Port, server.Database, "sa", server.SuperPassword), default);
            Assert.Equal(CheckLevel.Warning, asAdmin.Items.Single(i => i.Key == "admin").Level);
        }
        finally
        {
            await using var super = await server.OpenSuperAsync();
            await ExecAsync(super, $"IF USER_ID(N'{name}') IS NOT NULL DROP USER [{name}]; IF SUSER_ID(N'{name}') IS NOT NULL DROP LOGIN [{name}]");
            try { await ExecAsync(super, $"EXEC master.sys.xp_delete_files N'{bak}'"); } catch (SqlException) { /* nicht angelegt */ }
        }
    }

    private static BackupJob Job(DatabaseKind kind, string host, int port, string db, string user, string password) => new()
    {
        Name = "Prüfung", Kind = kind, Host = host, Port = port, Database = db, User = user, Password = password,
        Container = "", ServerBackupDir = "/tmp", TrustServerCertificate = true,
    };

    private static async Task<NpgsqlConnection> OpenPgAsync(PgTestServer server, string user, string password)
    {
        var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder
        {
            Host = server.Host, Port = server.Port, Database = server.Database, Username = user, Password = password, Pooling = false,
        }.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    private static SqlConnection OpenSql(SqlTestServer server, string user, string password, string db) => new(new SqlConnectionStringBuilder
    {
        DataSource = $"tcp:{server.Host},{server.Port}", InitialCatalog = db, UserID = user, Password = password,
        TrustServerCertificate = true, Pooling = false,
    }.ConnectionString);

    private static async Task ExecAsync(System.Data.Common.DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(System.Data.Common.DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }
}

public sealed class BackupDumpArgsTests
{
    [Fact]
    public void Dump_in_docker_uses_the_containers_own_port()
    {
        var job = new BackupJob { Kind = DatabaseKind.PostgreSql, Host = "127.0.0.1", Port = 55432, Database = "itdesk", User = "itdesk_backup", Container = "itdesk-pg" };
        var args = BackupRunner.DumpArgs(job);
        Assert.Equal(["exec", "-e", "PGPASSWORD", "itdesk-pg", "pg_dump", "-Fc", "-h", "127.0.0.1", "-p", "5432", "-U", "itdesk_backup", "itdesk"], args);
    }

    [Fact]
    public void Dump_without_docker_uses_host_and_port()
    {
        var job = new BackupJob { Kind = DatabaseKind.PostgreSql, Host = "db.firma.local", Port = 55432, Database = "itdesk", User = "itdesk_backup" };
        Assert.Equal(["-Fc", "-h", "db.firma.local", "-p", "55432", "-U", "itdesk_backup", "itdesk"], BackupRunner.DumpArgs(job));
    }
}
