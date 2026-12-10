using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ITDesk.Protocols.Ssh;

namespace ITDesk.Protocols.Ftp;

public enum FtpSecurity
{
    /// <summary>Unverschlüsselt (Passwort im Klartext!).</summary>
    Plain,
    /// <summary>Explizites FTPS: AUTH TLS auf Port 21.</summary>
    Explicit,
    /// <summary>Implizites FTPS: TLS ab Verbindungsbeginn (Port 990).</summary>
    Implicit,
}

/// <summary>Zertifikat eines FTPS-Servers, das nicht automatisch vertrauenswürdig ist.</summary>
public sealed record FtpCertificate(string Host, string Subject, string Issuer, string Thumbprint, SslPolicyErrors Errors);

public sealed class FtpException(string message, int code = 0, Exception? inner = null) : IOException(message, inner)
{
    public int Code { get; } = code;
    public bool IsAuthentication => Code is 530 or 430;
}

/// <summary>
/// FTP/FTPS-Client (RFC 959, 2228, 2428, 3659, 4217) für den Dateibrowser: passive Datenverbindungen (EPSV/PASV),
/// Auflisten über MLSD (sonst LIST), binäre Übertragung, TLS für Steuer- und Datenkanal (PROT P).
/// Befehle laufen nacheinander (ein Steuerkanal).
/// </summary>
public sealed class FtpSession(string host, int port, FtpSecurity security) : IRemoteFileSystem
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private TcpClient? _control;
    private Stream? _stream;
    private StreamReader? _reader;
    private bool _mlsd;
    private bool _protectData;
    private Encoding _encoding = Encoding.UTF8;
    private IPAddress? _serverAddress;
    private bool _disposed;

    public string Protocol => security == FtpSecurity.Plain ? "FTP" : "FTPS";
    public bool IsConnected => _control?.Connected == true && !_disposed;
    public string HomeDirectory { get; private set; } = "/";

    /// <summary>Entscheidet über nicht vertrauenswürdige Zertifikate (z. B. selbst signiert). Ohne Rückruf: ablehnen.</summary>
    public Func<FtpCertificate, Task<bool>>? VerifyCertificate { get; set; }

    private byte[]? _acceptedCertificate;
    private byte[]? _rejectedCertificate;

    // ───────────────────────────── Verbinden ─────────────────────────────

    public async Task ConnectAsync(string username, string? password, CancellationToken ct = default)
    {
        try { await ConnectCoreAsync(username, password, ct).ConfigureAwait(false); }
        catch (FtpCertificateAcceptedException)
        {
            // Bestätigtes Zertifikat: Verbindung einmal neu aufbauen und diesem Zertifikat vertrauen.
            CloseTransport();
            await ConnectCoreAsync(username, password, ct).ConfigureAwait(false);
        }
    }

    private void CloseTransport()
    {
        _reader?.Dispose();
        _stream?.Dispose();
        _control?.Dispose();
        _reader = null;
        _stream = null;
        _control = null;
    }

    private bool IsAccepted(X509Certificate? cert) =>
        cert is not null && _acceptedCertificate is { } a && a.AsSpan().SequenceEqual(cert.GetRawCertData());

    private async Task ConnectCoreAsync(string username, string? password, CancellationToken ct)
    {
        _control = new TcpClient { NoDelay = true };
        using (var t = Linked(ct))
        {
            try { await _control.ConnectAsync(host.Trim('[', ']'), port, t.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new FtpException($"Zeitüberschreitung beim Verbinden mit {host}:{port}."); }
            catch (SocketException ex)
            {
                throw new FtpException(ex.SocketErrorCode switch
                {
                    SocketError.ConnectionRefused => $"{host}:{port} lehnt die Verbindung ab – läuft dort ein FTP-Server?",
                    SocketError.HostNotFound or SocketError.NoData => $"Host „{host}“ nicht gefunden.",
                    _ => $"Verbindung zu {host}:{port} fehlgeschlagen: {ex.Message}",
                }, 0, ex);
            }
        }
        _serverAddress = (_control.Client.RemoteEndPoint as IPEndPoint)?.Address;
        _stream = _control.GetStream();
        if (security == FtpSecurity.Implicit) _stream = await StartTlsAsync(_stream, ct).ConfigureAwait(false);
        SetReader();

        Expect(await ReadReplyAsync(ct).ConfigureAwait(false), 2, "Begrüßung");

        if (security == FtpSecurity.Explicit)
        {
            var auth = await CommandAsync("AUTH TLS", ct).ConfigureAwait(false);
            if (auth.Code != 234) throw new FtpException("Der Server unterstützt kein FTPS (AUTH TLS).", auth.Code);
            _stream = await StartTlsAsync(_control.GetStream(), ct).ConfigureAwait(false);
            SetReader();
        }
        if (security != FtpSecurity.Plain)
        {
            await CommandAsync("PBSZ 0", ct).ConfigureAwait(false);
            _protectData = (await CommandAsync("PROT P", ct).ConfigureAwait(false)).Code / 100 == 2;
        }

        var user = await CommandAsync($"USER {Arg(string.IsNullOrEmpty(username) ? "anonymous" : username)}", ct).ConfigureAwait(false);
        if (user.Code == 331)
        {
            var pass = await CommandAsync($"PASS {Arg(password ?? "")}", ct).ConfigureAwait(false);
            if (pass.Code / 100 != 2) throw new FtpException("Anmeldung fehlgeschlagen – Benutzername oder Passwort falsch.", pass.Code);
        }
        else if (user.Code / 100 != 2) throw new FtpException("Anmeldung fehlgeschlagen – Benutzername oder Passwort falsch.", user.Code);

        var feat = await CommandAsync("FEAT", ct).ConfigureAwait(false);
        var features = feat.Code == 211 ? feat.Text.ToUpperInvariant() : "";
        _mlsd = features.Contains("MLST", StringComparison.Ordinal);
        if (features.Contains("UTF8", StringComparison.Ordinal)) await CommandAsync("OPTS UTF8 ON", ct).ConfigureAwait(false);
        else _encoding = Encoding.Latin1;
        SetReader();
        Expect(await CommandAsync("TYPE I", ct).ConfigureAwait(false), 2, "Binärmodus");
        HomeDirectory = ParsePwd((await CommandAsync("PWD", ct).ConfigureAwait(false)).Text) ?? "/";
    }

    private void SetReader() => _reader = new StreamReader(_stream!, _encoding, false, 4096, leaveOpen: true);

    private async Task<Stream> StartTlsAsync(Stream inner, CancellationToken ct)
    {
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
        FtpCertificate? rejected = null;
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host.Trim('[', ']'),
                RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                {
                    if (errors == SslPolicyErrors.None) return true;
                    if (cert is null) return false;
                    if (IsAccepted(cert)) return true;
                    _rejectedCertificate = cert.GetRawCertData();
                    rejected = new FtpCertificate(host, cert.Subject, cert.Issuer,
                        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(_rejectedCertificate)), errors);
                    return false;
                },
            }, ct).ConfigureAwait(false);
            return ssl;
        }
        catch (AuthenticationException ex) when (rejected is not null)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            // Steuerkanal: einmal nachfragen und mit dem bestätigten Zertifikat neu verbinden.
            if (VerifyCertificate is not null && _acceptedCertificate is null && await VerifyCertificate(rejected).ConfigureAwait(false))
            {
                _acceptedCertificate = _rejectedCertificate;
                throw new FtpCertificateAcceptedException(rejected);
            }
            throw new FtpException($"Das Zertifikat von {host} ist nicht vertrauenswürdig ({rejected.Errors}).", 0, ex);
        }
        catch (AuthenticationException ex)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw new FtpException($"TLS-Verbindung zu {host} fehlgeschlagen: {ex.Message}", 0, ex);
        }
    }

    // ───────────────────────────── Steuerkanal ─────────────────────────────

    private readonly record struct Reply(int Code, string Text);

    private async Task<Reply> CommandAsync(string command, CancellationToken ct)
    {
        if (command.Contains('\r') || command.Contains('\n')) throw new FtpException("Ungültiges Zeichen im Befehl.");
        var bytes = _encoding.GetBytes(command + "\r\n");
        await _stream!.WriteAsync(bytes, ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
        return await ReadReplyAsync(ct).ConfigureAwait(false);
    }

    private async Task<Reply> ReadReplyAsync(CancellationToken ct)
    {
        using var t = Linked(ct);
        var first = await _reader!.ReadLineAsync(t.Token).ConfigureAwait(false) ?? throw new FtpException("Der Server hat die Verbindung getrennt.");
        if (first.Length < 3 || !int.TryParse(first.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var code))
            throw new FtpException($"Unerwartete Antwort: {first}");
        var text = new StringBuilder(first.Length > 4 ? first[4..] : "");
        if (first.Length > 3 && first[3] == '-')
        {
            var end = first[..3] + " ";
            string? line;
            while ((line = await _reader.ReadLineAsync(t.Token).ConfigureAwait(false)) is not null)
            {
                if (line.StartsWith(end, StringComparison.Ordinal)) break;
                text.Append('\n').Append(line);
            }
        }
        return new Reply(code, text.ToString());
    }

    private static void Expect(Reply reply, int klass, string what)
    {
        if (reply.Code / 100 != klass) throw new FtpException($"{what}: {reply.Text} ({reply.Code})", reply.Code);
    }

    /// <summary>Pfad/Name als Argument: keine Zeilenumbrüche (Befehlsinjektion), Rest unverändert.</summary>
    private static string Arg(string s) => s.Contains('\r') || s.Contains('\n') || s.Contains('\0') ? throw new FtpException("Ungültiges Zeichen im Namen.") : s;

    private static CancellationTokenSource Linked(CancellationToken ct)
    {
        var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(Timeout);
        return t;
    }

    // ───────────────────────────── Datenkanal ─────────────────────────────

    private async Task<Stream> OpenDataAsync(CancellationToken ct)
    {
        var epsv = await CommandAsync("EPSV", ct).ConfigureAwait(false);
        IPEndPoint endpoint;
        if (epsv.Code == 229 && ParseEpsv(epsv.Text) is { } p && _serverAddress is not null) endpoint = new IPEndPoint(_serverAddress, p);
        else
        {
            var pasv = await CommandAsync("PASV", ct).ConfigureAwait(false);
            Expect(pasv, 2, "Passiver Modus");
            var parsed = ParsePasv(pasv.Text) ?? throw new FtpException("Ungültige PASV-Antwort.");
            // Gemeldete Adresse ignorieren (NAT/Missbrauch) – immer die Adresse des Steuerkanals nutzen.
            endpoint = new IPEndPoint(_serverAddress ?? parsed.Address, parsed.Port);
        }
        var data = new TcpClient { NoDelay = true };
        using (var t = Linked(ct)) await data.ConnectAsync(endpoint, t.Token).ConfigureAwait(false);
        Stream stream = data.GetStream();
        if (_protectData)
        {
            // Datenkanal: dasselbe Zertifikat wie der (bereits geprüfte) Steuerkanal genügt.
            var ssl = new SslStream(stream, false, (_, cert, _, errors) => errors == SslPolicyErrors.None || IsAccepted(cert)
                || (cert is not null && _stream is SslStream control && control.RemoteCertificate is { } rc && rc.GetRawCertData().AsSpan().SequenceEqual(cert.GetRawCertData())));
            await ssl.AuthenticateAsClientAsync(host.Trim('[', ']')).ConfigureAwait(false);
            stream = ssl;
        }
        return new OwnedStream(stream, data);
    }

    /// <summary>Datenübertragung: Befehl senden, Datenkanal nutzen, Abschluss (226/250) abwarten.</summary>
    private async Task TransferAsync(string command, Func<Stream, Task> work, CancellationToken ct, long restart = 0)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var data = await OpenDataAsync(ct).ConfigureAwait(false);
            if (restart > 0)
            {
                // REST gilt nur für den unmittelbar folgenden Befehl – deshalb unter derselben Sperre.
                var rest = await CommandAsync($"REST {restart.ToString(CultureInfo.InvariantCulture)}", ct).ConfigureAwait(false);
                if (rest.Code != 350) throw new FtpException($"Der Server kann Downloads nicht fortsetzen: {rest.Text} ({rest.Code})", rest.Code);
            }
            var start = await CommandAsync(command, ct).ConfigureAwait(false);
            if (start.Code is not (125 or 150)) throw new FtpException($"{start.Text} ({start.Code})", start.Code);
            await work(data).ConfigureAwait(false);
            await data.DisposeAsync().ConfigureAwait(false);
            var done = await ReadReplyAsync(ct).ConfigureAwait(false);
            if (done.Code / 100 != 2) throw new FtpException($"{done.Text} ({done.Code})", done.Code);
        }
        finally { _gate.Release(); }
    }

    private async Task<Reply> SimpleAsync(string command, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var r = await CommandAsync(command, ct).ConfigureAwait(false);
            if (r.Code / 100 is not (2 or 3)) throw new FtpException($"{r.Text} ({r.Code})", r.Code);
            return r;
        }
        finally { _gate.Release(); }
    }

    // ───────────────────────────── Dateioperationen ─────────────────────────────

    public async Task<IReadOnlyList<RemoteFile>> ListAsync(string path, CancellationToken ct = default)
    {
        var text = new StringBuilder();
        await TransferAsync(_mlsd ? $"MLSD {Arg(path)}" : $"LIST -a {Arg(path)}", async s =>
        {
            using var reader = new StreamReader(s, _encoding, false, 8192, leaveOpen: true);
            text.Append(await reader.ReadToEndAsync(ct).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);
        var files = _mlsd ? ParseMlsd(text.ToString(), path) : ShellFileSession.ParseLs(text.ToString(), path, epochTimes: false);
        return [.. files.OrderByDescending(f => f.IsDirectory).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public async Task<string> ResolveAsync(string path, CancellationToken ct = default)
    {
        var p = string.IsNullOrWhiteSpace(path) || path.Trim() == "~" ? HomeDirectory : path.Trim();
        if (p.StartsWith("~/", StringComparison.Ordinal)) p = RemotePath.Combine(HomeDirectory, p[2..]);
        await SimpleAsync($"CWD {Arg(p)}", ct).ConfigureAwait(false);
        return ParsePwd((await SimpleAsync("PWD", ct).ConfigureAwait(false)).Text) ?? p;
    }

    public async Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, bool resume = false)
    {
        var offset = resume ? PartialTransfer.DownloadOffset(localPath, await GetSizeAsync(remotePath, ct).ConfigureAwait(false)) : 0;
        await using (var fs = PartialTransfer.OpenPart(localPath, offset))
            await TransferAsync($"RETR {Arg(remotePath)}", s => PartialTransfer.CopyAsync(s, fs, progress, offset, ct), ct, offset).ConfigureAwait(false);
        PartialTransfer.Complete(localPath); // bei Abbruch bleibt die Teildatei zum Fortsetzen liegen
    }

    public async Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct, bool resume = false)
    {
        await using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        var offset = resume ? PartialTransfer.UploadOffset(fs.Length, await GetSizeAsync(remotePath, ct).ConfigureAwait(false)) : 0;
        if (offset > 0 && offset == fs.Length) { progress?.Report(offset); return; } // schon vollständig
        fs.Seek(offset, SeekOrigin.Begin);
        // Fortsetzen über APPE (anhängen) – verbreiteter als REST+STOR.
        await TransferAsync($"{(offset > 0 ? "APPE" : "STOR")} {Arg(remotePath)}", s => PartialTransfer.CopyAsync(fs, s, progress, offset, ct), ct).ConfigureAwait(false);
    }

    /// <summary>Größe über SIZE (RFC 3659); null, wenn der Server es nicht kann oder die Datei fehlt.</summary>
    public async Task<long?> GetSizeAsync(string path, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var r = await CommandAsync($"SIZE {Arg(path)}", ct).ConfigureAwait(false);
            return r.Code == 213 && long.TryParse(r.Text.Trim().Split(' ')[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Rechte über SITE CHMOD (von den meisten Unix-FTP-Servern unterstützt).</summary>
    public static string ChmodCommand(string path, short mode) => $"SITE CHMOD {Convert.ToString(mode, 8)} {Arg(path)}";

    public async Task ChangePermissionsAsync(string path, short mode, CancellationToken ct = default)
    {
        try { await SimpleAsync(ChmodCommand(path, mode), ct).ConfigureAwait(false); }
        catch (FtpException ex) when (ex.Code is 500 or 501 or 502 or 504)
        {
            throw new FtpException("Der FTP-Server unterstützt das Ändern von Rechten nicht (SITE CHMOD).", ex.Code, ex);
        }
    }

    public Task CreateDirectoryAsync(string path, CancellationToken ct = default) => SimpleAsync($"MKD {Arg(path)}", ct);

    public async Task RenameAsync(string from, string to, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rnfr = await CommandAsync($"RNFR {Arg(from)}", ct).ConfigureAwait(false);
            if (rnfr.Code != 350) throw new FtpException($"{rnfr.Text} ({rnfr.Code})", rnfr.Code);
            var rnto = await CommandAsync($"RNTO {Arg(to)}", ct).ConfigureAwait(false);
            if (rnto.Code / 100 != 2) throw new FtpException($"{rnto.Text} ({rnto.Code})", rnto.Code);
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteAsync(RemoteFile file, CancellationToken ct = default)
    {
        if (file.IsDirectory && !file.IsSymlink)
        {
            foreach (var child in await ListAsync(file.FullPath, ct).ConfigureAwait(false))
                await DeleteAsync(child, ct).ConfigureAwait(false);
            await SimpleAsync($"RMD {Arg(file.FullPath)}", ct).ConfigureAwait(false);
        }
        else await SimpleAsync($"DELE {Arg(file.FullPath)}", ct).ConfigureAwait(false);
    }

    // ───────────────────────────── Parser ─────────────────────────────

    /// <summary>„227 Entering Passive Mode (192,168,1,2,195,80)“.</summary>
    public static IPEndPoint? ParsePasv(string text)
    {
        var open = text.IndexOf('(');
        var close = open < 0 ? -1 : text.IndexOf(')', open);
        var body = open >= 0 && close > open ? text[(open + 1)..close] : text;
        var nums = body.Split(',').Select(s => s.Trim()).ToArray();
        if (nums.Length != 6 || !nums.All(n => byte.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out _))) return null;
        var b = nums.Select(n => byte.Parse(n, CultureInfo.InvariantCulture)).ToArray();
        return new IPEndPoint(new IPAddress(b[..4]), b[4] * 256 + b[5]);
    }

    /// <summary>„229 Entering Extended Passive Mode (|||6446|)“.</summary>
    public static int? ParseEpsv(string text)
    {
        var open = text.IndexOf('(');
        var close = open < 0 ? -1 : text.IndexOf(')', open);
        if (open < 0 || close <= open + 4) return null;
        var parts = text[(open + 1)..close].Split(text[open + 1]);
        return parts.Length >= 4 && int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and <= 65535 ? p : null;
    }

    /// <summary>„257 "/home/user" is the current directory“.</summary>
    public static string? ParsePwd(string text)
    {
        var start = text.IndexOf('"');
        if (start < 0) return null;
        var sb = new StringBuilder();
        for (var i = start + 1; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                if (i + 1 < text.Length && text[i + 1] == '"') { sb.Append('"'); i++; continue; }
                return sb.ToString();
            }
            sb.Append(text[i]);
        }
        return null;
    }

    /// <summary>MLSD-Zeilen: „type=file;size=12;modify=20240102030405;UNIX.mode=0644; name“.</summary>
    public static List<RemoteFile> ParseMlsd(string text, string dir)
    {
        var result = new List<RemoteFile>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var space = line.IndexOf(' ');
            if (space <= 0) continue;
            var name = line[(space + 1)..];
            var facts = line[..space].Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(f => f.Split('=', 2)).Where(f => f.Length == 2)
                .GroupBy(f => f[0].ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First()[1]);
            var type = facts.GetValueOrDefault("type", "file").ToLowerInvariant();
            if (type is "cdir" or "pdir" || !RemotePath.IsValidName(name)) continue;
            var isDir = type == "dir";
            var isLink = type.StartsWith("os.unix=slink", StringComparison.Ordinal) || type.StartsWith("os.unix=symlink", StringComparison.Ordinal);
            long.TryParse(facts.GetValueOrDefault("size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
            var modified = DateTime.TryParseExact(facts.GetValueOrDefault("modify")?.Split('.')[0], "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var m) ? m : DateTime.MinValue;
            var perms = "";
            if (facts.TryGetValue("unix.mode", out var mode) && int.TryParse(mode, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                perms = RemotePath.FormatPermissions(isDir, isLink, Convert.ToInt32(mode, 8));
            result.Add(new RemoteFile(name, RemotePath.Combine(dir, name), isDir, isLink, isDir ? 0 : size, modified, perms));
        }
        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_stream is not null && _gate.Wait(0))
            {
                var quit = _encoding.GetBytes("QUIT\r\n");
                _stream.Write(quit);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException) { /* beim Schließen egal */ }
        _reader?.Dispose();
        _stream?.Dispose();
        _control?.Dispose();
    }

    /// <summary>Datenstrom, der beim Schließen auch die TCP-Verbindung schließt.</summary>
    private sealed class OwnedStream(Stream inner, TcpClient client) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => inner.WriteAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private bool _closed;

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closed)
            {
                _closed = true;
                inner.Dispose();
                client.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_closed)
            {
                _closed = true;
                if (inner is SslStream ssl)
                {
                    try { await ssl.ShutdownAsync().ConfigureAwait(false); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* egal */ }
                }
                await inner.DisposeAsync().ConfigureAwait(false);
                client.Dispose();
            }
            GC.SuppressFinalize(this);
        }
    }
}

/// <summary>Der Benutzer hat ein nicht vertrauenswürdiges Zertifikat bestätigt – Verbindung mit diesem Zertifikat neu aufbauen.</summary>
internal sealed class FtpCertificateAcceptedException(FtpCertificate certificate) : Exception("Zertifikat bestätigt.")
{
    public FtpCertificate Certificate { get; } = certificate;
}
