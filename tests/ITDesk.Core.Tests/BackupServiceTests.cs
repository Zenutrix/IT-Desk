using ITDesk.BackupService;

namespace ITDesk.Core.Tests;

/// <summary>Logik des Backup-Dienstes (tools/backup-service): Zeitplan, Aufbewahrung, Dateinamen, Einstellungen, Zugriff.</summary>
public class BackupServiceTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    [Fact]
    public void Next_run_is_the_next_time_today_or_tomorrow()
    {
        var now = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 14, 30, 0, TimeSpan.Zero), BackupSchedule.NextRun(["02:15", "14:30"], now, Utc));
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 2, 15, 0, TimeSpan.Zero), BackupSchedule.NextRun(["02:15"], now, Utc));
        // Genau jetzt fällig zählt nicht als „nächster“ Lauf (sonst liefe er doppelt).
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero), BackupSchedule.NextRun(["10:00"], now, Utc));
        Assert.Null(BackupSchedule.NextRun([], now, Utc));
    }

    [Fact]
    public void Times_are_parsed_strictly()
    {
        Assert.True(BackupSchedule.TryParseTimes("02:15, 14:30", out var times));
        Assert.Equal(["02:15", "14:30"], times);
        Assert.True(BackupSchedule.TryParseTimes("2:05", out times));
        Assert.Equal(["02:05"], times);
        Assert.False(BackupSchedule.TryParseTimes("25:00", out _));
        Assert.False(BackupSchedule.TryParseTimes("abends", out _));
        Assert.False(BackupSchedule.TryParseTimes("", out _));
    }

    private const string IdA = "a1b2c3d4e5f6";
    private const string IdB = "0f9e8d7c6b5a";

    private static BackupJob JobFor(string name, string id, int keep, string? legacyPrefix = null) =>
        new() { Name = name, Id = id, Keep = keep, LegacyPrefix = legacyPrefix, FilesById = true };

    [Fact]
    public void File_names_are_safe_sortable_and_carry_the_job_id()
    {
        var at = new DateTimeOffset(2026, 12, 12, 2, 15, 0, TimeSpan.Zero);
        Assert.Equal($"itdesk-nachtliche-sicherung-{IdA}-20261212-021500.dump", BackupFiles.Name(JobFor("Nächtliche Sicherung!", IdA, 3), ".dump", at));
        Assert.Equal($"itdesk-job-{IdA}-20261212-021500.bak", BackupFiles.Name(JobFor("../..", IdA, 3), ".bak", at));
    }

    [Fact]
    public void Retention_deletes_only_older_backups_of_the_same_job()
    {
        string[] names =
        [
            $"itdesk-nachts-{IdA}-20261201-021500.dump", $"itdesk-nachts-{IdA}-20261203-021500.dump", $"itdesk-nachts-{IdA}-20261202-021500.dump",
            $"itdesk-mittags-{IdB}-20261101-120000.dump", "notizen.txt", $"itdesk-nachts-{IdA}-20261204-021500.dump.part",
        ];
        Assert.Equal([$"itdesk-nachts-{IdA}-20261201-021500.dump"], BackupFiles.ToDelete(names, JobFor("Nachts", IdA, keep: 2)));
        Assert.Empty(BackupFiles.ToDelete(names, JobFor("Nachts", IdA, keep: 5)));
    }

    [Fact]
    public void Retention_follows_the_job_id_after_renaming_and_ignores_other_jobs_of_the_same_name()
    {
        string[] names =
        [
            $"itdesk-nachts-{IdA}-20261201-021500.dump",      // vor dem Umbenennen
            $"itdesk-taeglich-{IdA}-20261202-021500.dump",    // danach
            $"itdesk-taeglich-{IdA}-20261203-021500.dump",
            $"itdesk-taeglich-{IdB}-20261101-021500.dump",    // anderer Auftrag gleichen Namens
            "itdesk-taeglich-20261001-021500.dump",           // altes Namensschema, gehört einem früheren Auftrag
        ];
        Assert.Equal([$"itdesk-nachts-{IdA}-20261201-021500.dump"], BackupFiles.ToDelete(names, JobFor("Täglich", IdA, keep: 2)));
        // Ein neu angelegter Auftrag mit altem Namen übernimmt keine alten Dateien.
        Assert.Empty(BackupFiles.ToDelete(names, JobFor("Täglich", IdB, keep: 1)));
    }

    [Fact]
    public void Retention_of_an_upgraded_job_includes_its_old_file_names()
    {
        string[] names =
        [
            "itdesk-nachts-20261201-021500.dump", "itdesk-nachts-20261202-021500.dump",
            $"itdesk-nachts-{IdA}-20261203-021500.dump", $"itdesk-nachts-{IdA}-20261204-021500.dump",
            // „Nachts 2“ nach altem Schema: gleicher Anfang, gehört aber nicht dazu
            "itdesk-nachts-2-20261101-021500.dump",
        ];
        var job = JobFor("Nachts", IdA, keep: 2, legacyPrefix: "itdesk-nachts-");
        // Nach Zeit sortiert, nicht nach Name: die beiden alten zuerst.
        Assert.Equal(["itdesk-nachts-20261201-021500.dump", "itdesk-nachts-20261202-021500.dump"], BackupFiles.ToDelete(names, job));
    }

    [Fact]
    public void Jobs_from_an_older_version_keep_their_old_file_names_new_jobs_do_not()
    {
        var dir = Path.Combine(Path.GetTempPath(), "itdesk-bs-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var jsonDir = dir.Replace("\\", "\\\\", StringComparison.Ordinal);
            // settings.json einer älteren Version: kein FilesById, kein LegacyPrefix
            File.WriteAllText(Path.Combine(dir, "settings.json"),
                $$"""{"jobs":[{"id":"{{IdA}}","name":"Nachts","host":"127.0.0.1","port":5432,"database":"itdesk","user":"itdesk_backup","password":"x","times":["02:15"],"keep":3,"targets":[{"kind":"Folder","path":"{{jsonDir}}"}]}]}""");
            var store = new SettingsStore(dir);
            var old = store.Find(IdA)!;
            Assert.True(old.FilesById);
            Assert.Equal("itdesk-nachts-", old.LegacyPrefix);

            // Aus der Oberfläche gespeichert (ohne diese Felder): bleibt erhalten, auch nach dem Umbenennen.
            var edited = store.Find(IdA)!;
            edited.Name = "Täglich";
            edited.LegacyPrefix = null;
            edited.FilesById = false;
            Assert.True(store.Save(edited).Ok);
            Assert.Equal("itdesk-nachts-", new SettingsStore(dir).Find(IdA)!.LegacyPrefix);

            // Neuer Auftrag mit dem alten Namen: keine alten Dateien.
            var fresh = store.Save(new BackupJob
            {
                Name = "Nachts", Host = "127.0.0.1", Port = 5432, Database = "itdesk", User = "itdesk_backup", Password = "x", Times = ["02:15"],
                Targets = [new BackupTarget { Kind = TargetKind.Folder, Path = dir }],
            });
            Assert.True(fresh.Ok);
            var created = store.Find(fresh.Id!)!;
            Assert.True(created.FilesById);
            Assert.Null(created.LegacyPrefix);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Two_jobs_with_the_same_file_names_are_refused()
    {
        var dir = Path.Combine(Path.GetTempPath(), "itdesk-bs-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SettingsStore(dir);
            BackupJob Job(string name) => new()
            {
                Name = name, Host = "127.0.0.1", Port = 5432, Database = "itdesk", User = "itdesk_backup", Password = "x", Times = ["02:15"],
                Targets = [new BackupTarget { Kind = TargetKind.Folder, Path = dir }],
            };
            var first = store.Save(Job("Nachts"));
            Assert.True(first.Ok);
            // Gleicher Dateiname-Anfang („itdesk-nachts-“) würde die Aufbewahrung beider Aufträge vermischen.
            var clash = store.Save(Job("nachts!"));
            Assert.False(clash.Ok);
            Assert.Contains(clash.Problems, p => p.Contains("Nachts", StringComparison.Ordinal));
            // Den eigenen Auftrag unter gleichem Namen erneut speichern geht.
            var again = Job("Nachts");
            again.Id = first.Id!;
            Assert.True(store.Save(again).Ok);
            Assert.True(store.Save(Job("Mittags")).Ok);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Saving_a_job_without_passwords_keeps_the_stored_ones()
    {
        var stored = new BackupJob
        {
            Id = "a", Name = "Nachts", Password = "db-geheim",
            Targets = [new BackupTarget { Kind = TargetKind.Sftp, Host = "nas", Password = "sftp-geheim", Fingerprint = "SHA256:abc" }],
        };
        var incoming = new BackupJob
        {
            Id = "a", Name = "Nachts neu", Password = "",
            Targets = [new BackupTarget { Kind = TargetKind.Sftp, Host = "nas", Password = "" }],
        };
        var merged = BackupJob.MergeSecrets(incoming, stored);
        Assert.Equal("Nachts neu", merged.Name);
        Assert.Equal("db-geheim", merged.Password);
        Assert.Equal("sftp-geheim", merged.Targets[0].Password);
        Assert.Equal("SHA256:abc", merged.Targets[0].Fingerprint);

        // Bewusst neu lernen (Server neu aufgesetzt): Fingerabdruck verwerfen, Kennwort behalten.
        incoming.Targets[0].ResetFingerprint = true;
        var reset = BackupJob.MergeSecrets(incoming, stored);
        Assert.Equal("", reset.Targets[0].Fingerprint);
        Assert.Equal("sftp-geheim", reset.Targets[0].Password);
        Assert.False(reset.Targets[0].ResetFingerprint);
        incoming.Targets[0].ResetFingerprint = false;

        // Anderer Host: Fingerabdruck gilt nicht mehr.
        incoming.Targets[0].Host = "anderes-nas";
        Assert.Equal("", BackupJob.MergeSecrets(incoming, stored).Targets[0].Fingerprint);

        // Die Oberfläche bekommt nie ein Kennwort zurück.
        var view = stored.ForDisplay();
        Assert.Equal("", view.Password);
        Assert.Equal("", view.Targets[0].Password);
        Assert.True(view.HasPassword);
    }

    [Fact]
    public void Stored_database_password_only_for_the_same_server()
    {
        BackupJob Stored() => new()
        {
            Id = "a", Kind = DatabaseKind.PostgreSql, Host = "127.0.0.1", Port = 5432, User = "itdesk_backup", Container = "itdesk-postgres",
            TrustServerCertificate = true, Password = "db-geheim",
        };
        BackupJob Incoming() { var j = Stored(); j.Password = ""; return j; }
        Assert.Equal("db-geheim", BackupJob.MergeSecrets(Incoming(), Stored()).Password);

        // Sonst ließe sich das Kennwort über „Verbindung prüfen“ an einen eigenen Port oder Server schicken.
        foreach (var change in new Action<BackupJob>[]
        {
            j => j.Port = 1, j => j.Host = "angreifer", j => j.User = "anderer", j => j.Kind = DatabaseKind.SqlServer,
            j => j.Container = "anderer", j => j.TrustServerCertificate = false,
        })
        {
            var incoming = Incoming();
            change(incoming);
            Assert.Equal("", BackupJob.MergeSecrets(incoming, Stored()).Password);
        }
    }

    [Fact]
    public void Remote_database_connections_verify_the_server()
    {
        var remote = new BackupJob
        {
            Name = "Nachts", Kind = DatabaseKind.SqlServer, Host = "db01.firma.local", Port = 1433, Database = "itdesk", User = "itdesk_backup",
            Password = "x", ServerBackupDir = "D:\\Backup", TrustServerCertificate = true, Targets = [new() { Path = "/srv/x" }],
        };
        // „Zertifikat nicht prüfen“ nur, wenn die Datenbank auf diesem Rechner läuft.
        Assert.Contains(remote.Validate(), p => p.Contains("Zertifikat", StringComparison.Ordinal));
        Assert.Contains("Trust Server Certificate=False", BackupRunner.SqlConnectionString(remote), StringComparison.OrdinalIgnoreCase);
        remote.Kind = DatabaseKind.PostgreSql;
        var pg = new Npgsql.NpgsqlConnectionStringBuilder(BackupRunner.PgConnectionString(remote));
        Assert.Equal(Npgsql.SslMode.VerifyFull, pg.SslMode);
        Assert.Contains("ScramSHA256", pg.RequireAuth, StringComparison.Ordinal);

        var local = new BackupJob
        {
            Name = "Nachts", Kind = DatabaseKind.SqlServer, Host = "127.0.0.1", Port = 1433, Database = "itdesk", User = "itdesk_backup",
            Password = "x", ServerBackupDir = "D:\\Backup", TrustServerCertificate = true, Targets = [new() { Path = "/srv/x" }],
        };
        Assert.DoesNotContain(local.Validate(), p => p.Contains("Zertifikat", StringComparison.Ordinal));
        Assert.Contains("Trust Server Certificate=True", BackupRunner.SqlConnectionString(local), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SqlServer_backup_files_on_the_server_are_unique_per_run()
    {
        var a = new BackupJob { Id = "aaaa1111", Kind = DatabaseKind.SqlServer, Container = "itdesk-mssql" };
        var b = new BackupJob { Id = "bbbb2222", Kind = DatabaseKind.SqlServer, Container = "itdesk-mssql" };
        // Zwei Aufträge zur gleichen Uhrzeit dürfen sich die Datei nicht gegenseitig überschreiben.
        Assert.NotEqual(BackupRunner.ServerBackupFile(a), BackupRunner.ServerBackupFile(a));
        Assert.Contains("aaaa1111", BackupRunner.ServerBackupFile(a), StringComparison.Ordinal);
        Assert.StartsWith("/var/opt/mssql/data/", BackupRunner.ServerBackupFile(b), StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_folder_with_files_of_ordinary_users_is_detected()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)) return;
        var dir = Path.Combine(Path.GetTempPath(), "itdesk-owner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "token"), "untergeschoben");
            // Eine Datei, die ein normaler Benutzer angelegt hat, darf der Dienst (als SYSTEM) nicht übernehmen.
            Assert.Contains("token", SettingsStore.ForeignOwnedEntries(dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Web_access_needs_local_host_and_token()
    {
        var guard = new AccessGuard("geheimes-token");
        Assert.True(guard.IsAllowed("localhost:8765", "geheimes-token"));
        Assert.True(guard.IsAllowed("127.0.0.1:8765", "geheimes-token"));
        Assert.True(guard.IsAllowed("[::1]:8765", "geheimes-token"));
        Assert.False(guard.IsAllowed("angreifer.example:8765", "geheimes-token")); // DNS-Rebinding
        Assert.False(guard.IsAllowed("localhost:8765", "falsch"));
        Assert.False(guard.IsAllowed("localhost:8765", null));
    }

    [Fact]
    public void Login_link_works_once_and_expires()
    {
        var now = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        var guard = new AccessGuard("geheimes-token", () => now);

        var code = guard.NewLoginCode();
        var session = guard.RedeemLoginCode(code);
        Assert.NotNull(session);
        Assert.True(guard.IsValidSession(session));
        Assert.Null(guard.RedeemLoginCode(code)); // nur einmal

        var late = guard.NewLoginCode();
        now = now.AddMinutes(6);
        Assert.Null(guard.RedeemLoginCode(late)); // abgelaufen

        Assert.Null(guard.RedeemLoginCode(guard.NewLoginCode()[..^2] + "xx")); // verändert
        Assert.Null(new AccessGuard("anderes-token", () => now).RedeemLoginCode(guard.NewLoginCode()));
        Assert.Null(guard.RedeemLoginCode(null));
        Assert.Null(guard.RedeemLoginCode("unsinn"));

        // Link und Sitzung sind nicht austauschbar.
        Assert.False(guard.IsValidSession(guard.NewLoginCode()));
        var fresh = guard.RedeemLoginCode(guard.NewLoginCode())!;
        Assert.Null(guard.RedeemLoginCode(fresh));

        Assert.True(guard.IsValidSession(fresh));
        now = now.AddHours(13);
        Assert.False(guard.IsValidSession(fresh)); // Sitzung läuft ab
        Assert.False(guard.IsValidSession(null));
    }

    [Fact]
    public void Key_login_gives_session()
    {
        var guard = new AccessGuard("geheimes-token");
        Assert.True(guard.IsValidSession(guard.LoginWithKey("geheimes-token")));
        Assert.Null(guard.LoginWithKey("falsch"));
        Assert.Null(guard.LoginWithKey(null));
    }

    [Fact]
    public void Session_requests_only_from_own_page()
    {
        Assert.True(AccessGuard.IsSameOrigin(null, "localhost:8765"));
        Assert.True(AccessGuard.IsSameOrigin("http://localhost:8765", "localhost:8765"));
        Assert.True(AccessGuard.IsSameOrigin("http://127.0.0.1:8765", "127.0.0.1:8765"));
        Assert.False(AccessGuard.IsSameOrigin("http://localhost:3000", "localhost:8765")); // andere Seite auf diesem Rechner
        Assert.False(AccessGuard.IsSameOrigin("https://angreifer.example", "localhost:8765"));
        Assert.False(AccessGuard.IsSameOrigin("null", "localhost:8765"));
    }

    [Fact]
    public void Job_validation_explains_problems()
    {
        var job = new BackupJob { Name = "", Database = "itdesk; drop", Times = ["02:15"] };
        var problems = job.Validate();
        Assert.Contains(problems, p => p.Contains("Name", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("Datenbank", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("Ziel", StringComparison.Ordinal));

        var ok = new BackupJob
        {
            Name = "Nachts", Host = "127.0.0.1", Port = 5432, Database = "itdesk", User = "itdesk_backup", Times = ["02:15"],
            Targets = [new BackupTarget { Kind = TargetKind.Folder, Path = "/srv/sicherung" }],
        };
        Assert.Empty(ok.Validate());
    }
}
