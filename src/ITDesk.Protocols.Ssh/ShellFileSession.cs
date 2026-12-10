using System.Globalization;
using Renci.SshNet.Common;
using Renci.SshNet;

namespace ITDesk.Protocols.Ssh;

/// <summary>
/// Rückfall für Server ohne SFTP-Subsystem (ältere Appliances, gehärtete Server): Dateien wie bei SCP über
/// Befehle der SSH-Verbindung übertragen – Auflisten mit <c>ls</c>, Lesen/Schreiben mit <c>cat</c>,
/// Ordner und Umbenennen mit <c>mkdir</c>/<c>mv</c>/<c>rm</c>. Eine einzige Anmeldung (kein zweiter Login für SCP).
/// Alle Pfade gehen als POSIX-Zeichenkette in einfachen Anführungszeichen an die Shell.
/// </summary>
public sealed class ShellFileSession : SshConnectionBase, IRemoteFileSystem
{
    private SshClient? _client;
    private bool _epochTimes = true;

    public string Protocol => "SCP";
    public bool IsConnected => _client?.IsConnected == true;
    public string HomeDirectory { get; private set; } = "/";

    public async Task ConnectAsync(SshConnectOptions options, CancellationToken ct = default)
    {
        if (_client is not null) throw new InvalidOperationException("Die Sitzung wurde bereits gestartet.");
        _client = await ConnectClientAsync(options with { Forwards = [] }, ci => new SshClient(ci), null, ct).ConfigureAwait(false);
        var home = (await RunAsync("cd && pwd", ct).ConfigureAwait(false)).Trim();
        HomeDirectory = home.StartsWith('/') ? home : "/";
    }

    private SshClient Client => _client is { IsConnected: true } c ? c : throw new SshConnectionException("Die SSH-Verbindung ist getrennt.");

    /// <summary>Zeichenkette für die POSIX-Shell quoten.</summary>
    public static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    private async Task<string> RunAsync(string command, CancellationToken ct)
    {
        using var cmd = Client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(60);
        await cmd.ExecuteAsync(ct).ConfigureAwait(false);
        if (cmd.ExitStatus is not 0)
        {
            var err = cmd.Error.Trim();
            throw new IOException(err.Length > 0 ? err.Split('\n')[^1] : $"Befehl fehlgeschlagen (Code {cmd.ExitStatus}).");
        }
        return cmd.Result;
    }

    public async Task<IReadOnlyList<RemoteFile>> ListAsync(string path, CancellationToken ct = default)
    {
        string output;
        if (_epochTimes)
        {
            try { output = await RunAsync($"LC_ALL=C ls -lan --time-style=+%s -- {Quote(path)}", ct).ConfigureAwait(false); }
            catch (IOException)
            {
                // BusyBox und BSD kennen --time-style nicht.
                _epochTimes = false;
                output = await RunAsync($"LC_ALL=C ls -lan -- {Quote(path)}", ct).ConfigureAwait(false);
            }
        }
        else output = await RunAsync($"LC_ALL=C ls -lan -- {Quote(path)}", ct).ConfigureAwait(false);
        return [.. ParseLs(output, path, _epochTimes).OrderByDescending(f => f.IsDirectory).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Ausgabe von <c>ls -lan</c> lesen (mit Unix-Zeit bei <c>--time-style=+%s</c>, sonst „Mon TT HH:MM“ bzw. „Mon TT JJJJ“).</summary>
    public static List<RemoteFile> ParseLs(string output, string dir, bool epochTimes)
    {
        var result = new List<RemoteFile>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length < 10 || line.StartsWith("total", StringComparison.Ordinal) || "-dlcbps".IndexOf(line[0]) < 0) continue;
            var fields = SplitFields(line, epochTimes ? 6 : 8, out var rest);
            if (fields is null) continue;
            var perms = fields[0];
            var isDir = perms[0] == 'd';
            var isLink = perms[0] == 'l';
            long.TryParse(fields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
            DateTime modified;
            if (epochTimes)
                modified = long.TryParse(fields[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch) ? DateTimeOffset.FromUnixTimeSeconds(epoch).UtcDateTime : DateTime.MinValue;
            else
                modified = ParseLsDate(fields[5], fields[6], fields[7]);
            var name = rest;
            if (isLink && name.IndexOf(" -> ", StringComparison.Ordinal) is var arrow and > 0) name = name[..arrow];
            if (!RemotePath.IsValidName(name)) continue;
            // Verlinkte Ordner: Ziel endet nicht auf eine Datei – ohne zusätzliche Abfrage als Datei behandeln, außer das Ziel endet auf „/“.
            if (isLink && rest.EndsWith('/')) isDir = true;
            var mode = 0;
            for (var i = 0; i < 9 && i + 1 < perms.Length; i++) if (perms[i + 1] != '-') mode |= 1 << (8 - i);
            result.Add(new RemoteFile(name, RemotePath.Combine(dir, name), isDir, isLink, isDir ? 0 : size, modified, perms.Length >= 10 ? perms[..10] : perms));
        }
        return result;
    }

    private static string[]? SplitFields(string line, int count, out string rest)
    {
        var fields = new string[count];
        var pos = 0;
        rest = "";
        for (var f = 0; f < count; f++)
        {
            while (pos < line.Length && line[pos] == ' ') pos++;
            var start = pos;
            while (pos < line.Length && line[pos] != ' ') pos++;
            if (start == pos) return null;
            fields[f] = line[start..pos];
        }
        if (pos < line.Length) pos++; // genau ein Trenner vor dem Namen
        rest = pos < line.Length ? line[pos..] : "";
        return fields;
    }

    private static readonly string[] Months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    private static DateTime ParseLsDate(string month, string day, string timeOrYear)
    {
        var m = Array.IndexOf(Months, month) + 1;
        if (m == 0 || !int.TryParse(day, out var d)) return DateTime.MinValue;
        try
        {
            if (timeOrYear.Contains(':'))
            {
                var parts = timeOrYear.Split(':');
                var now = DateTime.UtcNow;
                var date = new DateTime(now.Year, m, d, int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture), 0, DateTimeKind.Utc);
                return date > now.AddDays(1) ? date.AddYears(-1) : date;
            }
            return int.TryParse(timeOrYear, out var y) ? new DateTime(y, m, d, 0, 0, 0, DateTimeKind.Utc) : DateTime.MinValue;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or FormatException) { return DateTime.MinValue; }
    }

    public async Task<string> ResolveAsync(string path, CancellationToken ct = default)
    {
        var p = string.IsNullOrWhiteSpace(path) ? "~" : path.Trim();
        var target = p == "~" ? "" : p.StartsWith("~/", StringComparison.Ordinal) ? $"~/{Quote(p[2..])}" : $"-- {Quote(p)}";
        var resolved = (await RunAsync($"cd {target} && pwd", ct).ConfigureAwait(false)).Trim();
        return resolved.StartsWith('/') ? resolved : throw new IOException("Kein Verzeichnis: " + p);
    }

    /// <summary>Befehl zum Lesen ab einem Offset (Fortsetzen): <c>tail -c +N</c> zählt ab 1.</summary>
    public static string ReadFromCommand(string remotePath, long offset) =>
        offset > 0 ? $"tail -c +{offset + 1} -- {Quote(remotePath)}" : $"cat -- {Quote(remotePath)}";

    /// <summary>Rechte setzen über die Shell; Modus oktal (z. B. 644, 4755).</summary>
    public static string ChmodCommand(string remotePath, short mode) => $"chmod {Convert.ToString(mode, 8)} -- {Quote(remotePath)}";

    public async Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, bool resume = false)
    {
        var offset = resume ? PartialTransfer.DownloadOffset(localPath, await GetSizeAsync(remotePath, ct).ConfigureAwait(false)) : 0;
        using var cmd = Client.CreateCommand(ReadFromCommand(remotePath, offset));
        var run = cmd.ExecuteAsync(ct);
        await using (var fs = PartialTransfer.OpenPart(localPath, offset))
            await PartialTransfer.CopyAsync(cmd.OutputStream, fs, progress, offset, ct).ConfigureAwait(false);
        await run.ConfigureAwait(false);
        if (cmd.ExitStatus is not 0) throw new IOException(cmd.Error.Trim() is { Length: > 0 } e ? e : "Lesen fehlgeschlagen.");
        PartialTransfer.Complete(localPath); // bei Abbruch bleibt die Teildatei zum Fortsetzen liegen
    }

    public async Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct, bool resume = false)
    {
        await using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        var offset = resume ? PartialTransfer.UploadOffset(fs.Length, await GetSizeAsync(remotePath, ct).ConfigureAwait(false)) : 0;
        if (offset > 0 && offset == fs.Length) { progress?.Report(offset); return; } // schon vollständig
        fs.Seek(offset, SeekOrigin.Begin);
        using var cmd = Client.CreateCommand(offset > 0 ? $"cat >> {Quote(remotePath)}" : $"cat > {Quote(remotePath)}");
        var run = cmd.ExecuteAsync(ct);
        await using (var input = cmd.CreateInputStream())
            await PartialTransfer.CopyAsync(fs, input, progress, offset, ct).ConfigureAwait(false);
        await run.ConfigureAwait(false);
        if (cmd.ExitStatus is not 0) throw new IOException(cmd.Error.Trim() is { Length: > 0 } e ? e : "Schreiben fehlgeschlagen.");
    }

    public async Task<long?> GetSizeAsync(string path, CancellationToken ct = default)
    {
        // „wc -c <“ gibt es überall (GNU, BusyBox, BSD); nur reguläre Dateien.
        try
        {
            var text = await RunAsync($"test -f {Quote(path)} && wc -c < {Quote(path)}", ct).ConfigureAwait(false);
            return long.TryParse(text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;
        }
        catch (IOException) { return null; }
    }

    public Task ChangePermissionsAsync(string path, short mode, CancellationToken ct = default) => RunAsync(ChmodCommand(path, mode), ct);

    public Task CreateDirectoryAsync(string path, CancellationToken ct = default) => RunAsync($"mkdir -- {Quote(path)}", ct);

    public Task RenameAsync(string from, string to, CancellationToken ct = default) => RunAsync($"mv -- {Quote(from)} {Quote(to)}", ct);

    public Task DeleteAsync(RemoteFile file, CancellationToken ct = default) =>
        RunAsync(file.IsDirectory && !file.IsSymlink ? $"rm -rf -- {Quote(file.FullPath)}" : $"rm -f -- {Quote(file.FullPath)}", ct);

    public override void Dispose()
    {
        try { _client?.Disconnect(); } catch (Exception) { /* beim Schließen egal */ }
        _client?.Dispose();
        _client = null;
        DisposeJump();
    }

    /// <summary>Meldet der Server, dass das SFTP-Subsystem fehlt?</summary>
    public static bool IsMissingSftp(Exception ex) =>
        ex is SshConnectException { Kind: SshErrorKind.Other } && (ex.Message.Contains("subsystem", StringComparison.OrdinalIgnoreCase)
            || ex.InnerException?.Message.Contains("subsystem", StringComparison.OrdinalIgnoreCase) == true);
}
