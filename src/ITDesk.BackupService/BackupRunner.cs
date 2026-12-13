using System.Diagnostics;
using System.Security.Cryptography;
using ITDesk.Data.Server;
using ITDesk.Protocols.Ftp;
using ITDesk.Protocols.Ssh;
using Microsoft.Data.SqlClient;
using Npgsql;
using Renci.SshNet;

namespace ITDesk.BackupService;

/// <summary>
/// Ein Lauf: Datenbank sichern (pg_dump bzw. BACKUP DATABASE), auf alle Ziele kopieren, alte Sicherungen löschen,
/// Ergebnis an IT-Desk melden. Ein Lauf gilt nur als erfolgreich, wenn jedes Ziel die Datei hat.
/// </summary>
public sealed class BackupRunner(SettingsStore store, ILogger<BackupRunner> log)
{
    private readonly HashSet<string> _running = [];

    public bool IsRunning(string jobId)
    {
        lock (_running) return _running.Contains(jobId);
    }

    public async Task<RunRecord?> RunAsync(string jobId, DateTimeOffset? nextDue, CancellationToken ct)
    {
        if (store.Find(jobId) is not { } job) return null;
        lock (_running) if (!_running.Add(jobId)) return null;
        var started = DateTimeOffset.UtcNow;
        var temp = Path.Combine(Path.GetTempPath(), "itdesk-backup-" + Guid.NewGuid().ToString("N"));
        bool ok;
        string message;
        var problem = BackupProblem.Dump; // bis die Sicherungsdatei steht
        var failedTargets = 0;
        long size = 0;
        try
        {
            CreatePrivateDirectory(temp);
            var file = await DumpAsync(job, temp, started, ct);
            size = new FileInfo(file).Length;
            if (size == 0) throw new IOException("Die Sicherung ist leer.");
            problem = BackupProblem.Other;
            var failures = new List<string>();
            for (var i = 0; i < job.Targets.Count; i++)
            {
                try { await CopyToTargetAsync(job, i, file, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures.Add($"{job.Targets[i].Describe()}: {ex.Message}");
                }
            }
            ok = failures.Count == 0;
            failedTargets = failures.Count;
            problem = ok ? BackupProblem.None : BackupProblem.Targets;
            message = ok
                ? $"{Path.GetFileName(file)} ({size / 1024.0 / 1024.0:0.0} MB) auf {job.Targets.Count} Ziel(e) gesichert."
                : string.Join(" | ", failures);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ok = false;
            message = ex.Message;
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            lock (_running) _running.Remove(jobId);
        }

        if (job.Report)
        {
            try { await ReportAsync(job, ok ? BackupProblem.None : problem, failedTargets, nextDue, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                message += $" (Meldung an IT-Desk nicht möglich: {ex.Message})";
                log.LogWarning("Meldung an IT-Desk fehlgeschlagen: {Message}", ex.Message);
            }
        }
        var record = new RunRecord(job.Id, job.Name, started, DateTimeOffset.UtcNow, ok, message, size);
        store.AddHistory(record);
        if (ok) log.LogInformation("Sicherung {Job}: {Message}", job.Name, message);
        else log.LogError("Sicherung {Job} fehlgeschlagen: {Message}", job.Name, message);
        return record;
    }

    // ───────────────────────────── Sichern ─────────────────────────────

    private static async Task<string> DumpAsync(BackupJob job, string temp, DateTimeOffset at, CancellationToken ct)
    {
        if (job.Kind == DatabaseKind.PostgreSql)
        {
            var file = Path.Combine(temp, BackupFiles.Name(job, ".dump", at));
            // Kennwort über die Umgebung, nie auf der Befehlszeile (wäre in der Prozessliste sichtbar).
            var env = new Dictionary<string, string> { ["PGPASSWORD"] = job.Password };
            await RunToFileAsync(job.Container.Length > 0 ? "docker" : "pg_dump", DumpArgs(job), env, file, ct);
            return file;
        }

        var name = BackupFiles.Name(job, ".bak", at);
        var target = Path.Combine(temp, name);
        var serverPath = ServerBackupFile(job);
        try
        {
            await using (var conn = new SqlConnection(SqlConnectionString(job)))
            {
                await conn.OpenAsync(ct);
                await using var cmd = conn.CreateCommand();
                // COPY_ONLY: stört keine anderen Sicherungsketten (z. B. ein eigenes Wartungskonzept des Kunden).
                cmd.CommandText = $"BACKUP DATABASE [{job.Database}] TO DISK = @path WITH INIT, COPY_ONLY";
                cmd.CommandTimeout = 3600;
                cmd.Parameters.AddWithValue("@path", serverPath);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            if (job.Container.Length > 0) await RunAsync("docker", ["cp", $"{job.Container}:{serverPath}", target], ct);
            else File.Move(serverPath, target);
        }
        finally
        {
            // Auch nach einem Fehler: keine verwaiste Sicherung auf dem Server liegen lassen.
            if (job.Container.Length > 0)
            {
                try { await RunAsync("docker", ["exec", "-u", "0", job.Container, "rm", "-f", serverPath], CancellationToken.None); }
                catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception) { }
            }
            else
            {
                try { File.Delete(serverPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        return target;
    }

    /// <summary>
    /// Wohin SQL Server die Sicherung schreibt: je Lauf eindeutig. Mit einem festen Namen überschrieben sich zwei Aufträge
    /// derselben Instanz gegenseitig, und einer kopierte womöglich die Sicherung der anderen Datenbank unter eigenem Namen.
    /// </summary>
    internal static string ServerBackupFile(BackupJob job)
    {
        var file = $"itdesk-{job.Id}-{Guid.NewGuid():N}.bak";
        return job.Container.Length > 0 ? "/var/opt/mssql/data/" + file : Path.Combine(job.ServerBackupDir, file);
    }

    /// <summary>
    /// Argumente für pg_dump. Im Docker-Container läuft pg_dump neben der Datenbank und erreicht sie über deren eigenen
    /// Port (5432) – der Port im Auftrag ist der von außen (z. B. 55432) und gilt nur für die Meldung an IT-Desk.
    /// </summary>
    internal static string[] DumpArgs(BackupJob job)
    {
        var inDocker = job.Container.Length > 0;
        string[] dump = ["-Fc", "-h", inDocker ? "127.0.0.1" : job.Host,
            "-p", (inDocker ? 5432 : job.EffectivePort).ToString(System.Globalization.CultureInfo.InvariantCulture), "-U", job.User, job.Database];
        return inDocker ? ["exec", "-e", "PGPASSWORD", job.Container, "pg_dump", .. dump] : dump;
    }

    /// <summary>
    /// „Zertifikat nicht prüfen“ gilt nur für eine Datenbank auf diesem Rechner. Bei einem entfernten Server könnte sonst
    /// jemand dazwischen das Kennwort abgreifen.
    /// </summary>
    internal static string SqlConnectionString(BackupJob job) => new SqlConnectionStringBuilder
    {
        DataSource = $"tcp:{job.Host},{job.EffectivePort}",
        InitialCatalog = job.Kind == DatabaseKind.SqlServer ? "master" : job.Database,
        UserID = job.User,
        Password = job.Password,
        Encrypt = SqlConnectionEncryptOption.Mandatory,
        TrustServerCertificate = job.TrustServerCertificate && BackupJob.IsLoopback(job.Host),
        Pooling = false,
        ConnectTimeout = 15,
    }.ConnectionString;

    private static async Task RunToFileAsync(string exe, string[] args, Dictionary<string, string> env, string file, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = Process.Start(psi) ?? throw new IOException($"{exe} ließ sich nicht starten.");
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await using (var output = new FileStream(file, PrivateFile(FileMode.CreateNew)))
            await p.StandardOutput.BaseStream.CopyToAsync(output, ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0) throw new IOException($"{exe} meldet: {FirstLine(await stderr)}");
    }

    private static async Task RunAsync(string exe, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException($"{exe} ließ sich nicht starten.");
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.StandardOutput.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0) throw new IOException($"{exe} meldet: {FirstLine(await stderr)}");
    }

    /// <summary>
    /// Sicherungen enthalten die verpackten privaten Schlüssel aller Benutzer. Unter Linux deshalb nur für den Dienst lesbar
    /// (0600, Ordner 0700); unter Windows erben sie die Rechte des Ordners.
    /// </summary>
    private static FileStreamOptions PrivateFile(FileMode mode)
    {
        var o = new FileStreamOptions { Mode = mode, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) o.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return o;
    }

    internal static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string FirstLine(string s) =>
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "unbekannter Fehler";

    // ───────────────────────────── Ziele ─────────────────────────────

    private async Task CopyToTargetAsync(BackupJob job, int index, string file, CancellationToken ct)
    {
        var target = job.Targets[index];
        var name = Path.GetFileName(file);
        switch (target.Kind)
        {
            case TargetKind.Folder:
            {
                CreatePrivateDirectory(target.Path);
                var dest = Path.Combine(target.Path, name);
                // Nie einem untergeschobenen Link folgen: alte .part-Datei (bzw. Link) entfernen, dann exklusiv neu anlegen.
                File.Delete(dest + ".part");
                await using (var input = File.OpenRead(file))
                await using (var output = new FileStream(dest + ".part", PrivateFile(FileMode.CreateNew)))
                    await input.CopyToAsync(output, ct);
                File.Move(dest + ".part", dest, overwrite: true);
                foreach (var old in BackupFiles.ToDelete(Directory.EnumerateFiles(target.Path).Select(Path.GetFileName).OfType<string>(), job))
                    File.Delete(Path.Combine(target.Path, old));
                break;
            }
            case TargetKind.Sftp:
                await Task.Run(() => CopySftp(job, index, file, name), ct);
                break;
            default:
                await CopyFtpAsync(job, index, file, name, ct);
                break;
        }
    }

    private void CopySftp(BackupJob job, int index, string file, string name)
    {
        var t = job.Targets[index];
        using var client = new SftpClient(t.Host, t.Port > 0 ? t.Port : 22, t.User, t.Password);
        string? learned = null;
        client.HostKeyReceived += (_, e) =>
        {
            var fp = "SHA256:" + e.FingerPrintSHA256;
            // Beim ersten Mal merken (wie ssh), danach muss der Schlüssel passen – sonst könnte jemand mithören.
            if (t.Fingerprint.Length == 0) { learned = fp; e.CanTrust = true; }
            else e.CanTrust = string.Equals(t.Fingerprint, fp, StringComparison.Ordinal);
        };
        try { client.Connect(); }
        catch (Renci.SshNet.Common.SshConnectionException) when (t.Fingerprint.Length > 0)
        {
            throw new IOException("Der Host-Schlüssel des Servers hat sich geändert. Nur wenn das gewollt ist (Server neu aufgesetzt): Auftrag bearbeiten und beim Ziel „Fingerabdruck neu lernen“ anhaken.");
        }
        if (learned is not null) store.RememberFingerprint(job.Id, index, learned);
        var dir = t.Path.TrimEnd('/');
        if (!client.Exists(dir)) client.CreateDirectory(dir);
        using (var input = File.OpenRead(file)) client.UploadFile(input, $"{dir}/{name}.part");
        client.RenameFile($"{dir}/{name}.part", $"{dir}/{name}");
        var names = client.ListDirectory(dir).Where(f => f.IsRegularFile).Select(f => f.Name);
        foreach (var old in BackupFiles.ToDelete(names, job)) client.DeleteFile($"{dir}/{old}");
        client.Disconnect();
    }

    private async Task CopyFtpAsync(BackupJob job, int index, string file, string name, CancellationToken ct)
    {
        var t = job.Targets[index];
        var security = t.FtpMode switch { FtpMode.Implicit => FtpSecurity.Implicit, FtpMode.Plain => FtpSecurity.Plain, _ => FtpSecurity.Explicit };
        var port = t.Port > 0 ? t.Port : security == FtpSecurity.Implicit ? 990 : 21;
        using var ftp = new FtpSession(t.Host, port, security);
        string? learned = null;
        ftp.VerifyCertificate = cert =>
        {
            // Selbst signiertes Zertifikat: beim ersten Mal merken, danach muss es passen.
            if (t.Fingerprint.Length == 0) { learned = cert.Thumbprint; return Task.FromResult(true); }
            return Task.FromResult(string.Equals(t.Fingerprint, cert.Thumbprint, StringComparison.OrdinalIgnoreCase));
        };
        await ftp.ConnectAsync(t.User, t.Password, ct);
        if (learned is not null) store.RememberFingerprint(job.Id, index, learned);
        var dir = t.Path.TrimEnd('/');
        if (dir.Length == 0) dir = "/";
        try { await ftp.CreateDirectoryAsync(dir, ct); } catch (FtpException) { /* gibt es schon */ }
        var remote = dir == "/" ? "/" + name : $"{dir}/{name}";
        await ftp.UploadAsync(file, remote + ".part", null, ct);
        await ftp.RenameAsync(remote + ".part", remote, ct);
        var files = await ftp.ListAsync(dir, ct);
        foreach (var old in BackupFiles.ToDelete(files.Where(f => !f.IsDirectory).Select(f => f.Name), job))
            await ftp.DeleteAsync(files.First(f => f.Name == old), ct);
    }

    // ───────────────────────────── Meldung ─────────────────────────────

    /// <summary>Ergebnis an IT-Desk melden: nur Auftrags-ID und Fehlerart, die Einzelheiten bleiben im Verlauf auf dem Server.</summary>
    private static async Task ReportAsync(BackupJob job, BackupProblem problem, int failedTargets, DateTimeOffset? nextDue, CancellationToken ct)
    {
        System.Data.Common.DbConnection conn = job.Kind == DatabaseKind.PostgreSql
            ? new NpgsqlConnection(PgConnectionString(job))
            : new SqlConnection(new SqlConnectionStringBuilder(SqlConnectionString(job)) { InitialCatalog = job.Database }.ConnectionString);
        await using (conn)
        {
            await conn.OpenAsync(ct);
            await BackupStatusReport.WriteAsync(conn, job.Id, problem, failedTargets, DateTimeOffset.UtcNow, nextDue, ct);
        }
    }

    /// <summary>
    /// Auf diesem Rechner reicht TLS nach Möglichkeit. Ein entfernter Server muss sein Zertifikat ausweisen, und die Anmeldung
    /// läuft nur per SCRAM – so lässt sich weder mithören noch auf ein Klartext-Kennwort herabstufen.
    /// </summary>
    internal static string PgConnectionString(BackupJob job)
    {
        var b = new NpgsqlConnectionStringBuilder
        {
            Host = job.Host, Port = job.EffectivePort, Database = job.Database, Username = job.User, Password = job.Password,
            SslMode = SslMode.Prefer, Pooling = false, Timeout = 15,
        };
        if (!BackupJob.IsLoopback(job.Host))
        {
            b.SslMode = SslMode.VerifyFull;
            b.RequireAuth = "ScramSHA256";
        }
        return b.ConnectionString;
    }

    internal static string Fingerprint(byte[] data) => "SHA256:" + Convert.ToBase64String(SHA256.HashData(data)).TrimEnd('=');
}
