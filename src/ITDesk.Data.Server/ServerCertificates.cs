using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ITDesk.Core;

namespace ITDesk.Data.Server;

/// <summary>
/// Zertifikat des Datenbankservers per Fingerabdruck anheften – ohne Zertifizierungsstelle und ohne Verteilen auf die Clients.
/// Vertraut wird genau dem Zertifikat, das beim ersten Verbinden bestätigt wurde (Verbindungscode oder ausdrückliche
/// Bestätigung). Gemerkt wird es je Server (Art, Host, Port) im Profil des Benutzers.
/// </summary>
public static class ServerCertificates
{
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Ablage der gemerkten Zertifikate (Tests: <c>ITDESK_CERT_DIR</c>).</summary>
    public static string StoreDirectory =>
        Environment.GetEnvironmentVariable("ITDESK_CERT_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IT-Desk", "certs");

    /// <summary>SHA-256 des Zertifikats (DER), Großbuchstaben ohne Trennzeichen – wie <c>openssl x509 -fingerprint -sha256</c>.</summary>
    public static string Fingerprint(byte[] der) => Convert.ToHexString(SHA256.HashData(der));

    /// <summary>Zum Vorlesen und Vergleichen: Vierergruppen, z. B. „AB12 CD34 …“.</summary>
    public static string Format(string fingerprint) => string.Join(' ', Normalize(fingerprint).Chunk(4).Select(c => new string(c)));

    /// <summary>Gleicher Fingerabdruck, unabhängig von Schreibweise, Leerzeichen und Doppelpunkten.</summary>
    public static bool Matches(string? a, string? b) =>
        a is not null && b is not null && Normalize(a) is { Length: 64 } x && x == Normalize(b);

    internal static string Normalize(string fingerprint)
    {
        var sb = new StringBuilder(64);
        foreach (var c in fingerprint)
            if (Uri.IsHexDigit(c)) sb.Append(char.ToUpperInvariant(c));
            else if (c is not (':' or ' ' or '-')) return "";
        return sb.ToString();
    }

    private static string KeyFor(ServerProfile p)
    {
        var key = $"{p.Kind}:{p.Host.Trim().ToLowerInvariant()}:{p.Port}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..20].ToLowerInvariant();
    }

    /// <summary>
    /// Datei des gemerkten Zertifikats. Der Fingerabdruck steht im Namen: So ändert sich mit dem Zertifikat auch die
    /// Verbindungszeichenfolge, und kein Verbindungspool verwendet noch Verbindungen mit dem alten.
    /// </summary>
    public static string? PathFor(ServerProfile p)
    {
        var dir = StoreDirectory;
        if (!Directory.Exists(dir)) return null;
        return Directory.EnumerateFiles(dir, KeyFor(p) + "-*.cer").FirstOrDefault();
    }

    /// <summary>Gemerktes Zertifikat (DER) dieses Servers oder <c>null</c>.</summary>
    public static byte[]? Load(ServerProfile p)
    {
        var path = PathFor(p);
        if (path is null) return null;
        try { return File.ReadAllBytes(path); }
        catch (IOException) { return null; }
    }

    /// <summary>Fingerabdruck des gemerkten Zertifikats oder <c>null</c>.</summary>
    public static string? TrustedFingerprint(ServerProfile p) => Load(p) is { } der ? Fingerprint(der) : null;

    /// <summary>Diesem Zertifikat ab jetzt vertrauen (ersetzt ein bisher gemerktes).</summary>
    public static void Trust(ServerProfile p, byte[] der)
    {
        ArgumentNullException.ThrowIfNull(der);
        Forget(p);
        Directory.CreateDirectory(StoreDirectory);
        var path = Path.Combine(StoreDirectory, $"{KeyFor(p)}-{Fingerprint(der)[..16].ToLowerInvariant()}.cer");
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, der);
        File.Move(tmp, path, overwrite: true);
    }

    public static void Forget(ServerProfile p)
    {
        var dir = StoreDirectory;
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.EnumerateFiles(dir, KeyFor(p) + "-*.cer"))
        {
            try { File.Delete(f); }
            catch (IOException) { }
        }
    }

    /// <summary>
    /// Verlangt ein gemerktes Zertifikat für ein angeheftetes Profil. Ohne eines gäbe es nichts zu prüfen – dann muss der
    /// Benutzer erst bestätigen (Oberfläche: Verbindungscode oder Fingerabdruck vergleichen).
    /// </summary>
    public static byte[] RequireTrusted(ServerProfile p) =>
        Load(p) ?? throw new ServerCertificateException(null, changed: false);

    /// <summary>
    /// Nach einem Verbindungsfehler: Zeigt der Server inzwischen ein anderes Zertifikat als das gemerkte? Dann die passende
    /// Meldung, sonst <c>null</c> (auch wenn der Server gar nicht erreichbar ist).
    /// </summary>
    public static async Task<ServerCertificateException?> CheckChangedAsync(ServerProfile p, CancellationToken ct = default)
    {
        if (p.Tls != TlsMode.Pinned) return null;
        var trusted = Load(p);
        byte[] presented;
        try { presented = await FetchAsync(p, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return null; }
        if (trusted is not null && Fingerprint(trusted) == Fingerprint(presented)) return null;
        return new ServerCertificateException(presented, changed: trusted is not null);
    }

    /// <summary>
    /// Zertifikat des Servers abrufen, ohne Anmeldung und ohne Zugangsdaten zu senden (nur der TLS-Handshake).
    /// PostgreSQL: SSLRequest; SQL Server: TDS-PRELOGIN mit eingebettetem Handshake.
    /// </summary>
    public static async Task<byte[]> FetchAsync(ServerProfile p, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(FetchTimeout);
        var host = string.Equals(p.Host, "localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : p.Host;
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, p.Port, cts.Token).ConfigureAwait(false);
            var net = client.GetStream();
            Stream transport = p.Kind == ServerKind.SqlServer
                ? await TdsPrelogin.StartAsync(net, cts.Token).ConfigureAwait(false)
                : await PgSslRequestAsync(net, cts.Token).ConfigureAwait(false);
            byte[]? der = null;
            await using var ssl = new SslStream(transport, leaveInnerStreamOpen: true);
            try
            {
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = p.Host,
                    // TDS 7 bettet nur TLS 1.2 ein (TLS 1.3 gibt es bei SQL Server erst mit TDS 8 / Encrypt=Strict).
                    EnabledSslProtocols = p.Kind == ServerKind.SqlServer
                        ? System.Security.Authentication.SslProtocols.Tls12
                        : System.Security.Authentication.SslProtocols.None,
                    // Nur auslesen: Geprüft wird der Fingerabdruck, nicht Name oder Aussteller.
                    // Der Handshake darf abschließen: Danach wird nichts gesendet und die Verbindung geschlossen.
                    RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    {
                        der = cert?.GetRawCertData();
                        return der is not null;
                    },
                }, cts.Token).ConfigureAwait(false);
            }
            catch (System.Security.Authentication.AuthenticationException) when (der is not null) { }
            return der ?? throw new DataSourceException($"Der Server {p.Host}:{p.Port} hat kein Zertifikat gezeigt.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DataSourceException($"Der Server {p.Host}:{p.Port} antwortet nicht.");
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            throw new DataSourceException($"Der Server {p.Host}:{p.Port} ist nicht erreichbar: {ex.Message}", ex);
        }
    }

    private static async Task<Stream> PgSslRequestAsync(NetworkStream net, CancellationToken ct)
    {
        var request = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(request, 8);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(4), 80877103);
        await net.WriteAsync(request, ct).ConfigureAwait(false);
        var answer = new byte[1];
        await net.ReadExactlyAsync(answer, ct).ConfigureAwait(false);
        return answer[0] == (byte)'S'
            ? net
            : throw new DataSourceException("Der Datenbankserver bietet keine Verschlüsselung an (TLS ist dort ausgeschaltet).");
    }

    /// <summary>
    /// SQL Server (TDS 7): Erst ein PRELOGIN-Paket, danach laufen die TLS-Handshake-Nachrichten in PRELOGIN-Paketen.
    /// Dieser Stream verpackt und entpackt sie; nach dem Handshake wird die Verbindung verworfen.
    /// </summary>
    private sealed class TdsPrelogin(NetworkStream net) : Stream
    {
        private const byte PreloginType = 0x12;
        private const int MaxPayload = 4096 - 8;
        private int _remaining;
        private byte _packetId = 1;

        public static async Task<Stream> StartAsync(NetworkStream net, CancellationToken ct)
        {
            // Optionen: VERSION (6 Byte), ENCRYPTION (1 Byte: ENCRYPT_ON), Ende.
            byte[] payload = [0x00, 0, 11, 0, 6, 0x01, 0, 17, 0, 1, 0xFF, 0x10, 0, 0, 0, 0, 0, 0x01];
            var tds = new TdsPrelogin(net);
            await tds.WritePacketAsync(payload, ct).ConfigureAwait(false);
            var header = new byte[8];
            await net.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)) - 8;
            if (header[0] != 0x04 || length is < 1 or > 4096)
                throw new DataSourceException("Der Server antwortet nicht wie ein SQL Server.");
            var body = new byte[length];
            await net.ReadExactlyAsync(body, ct).ConfigureAwait(false);
            if (EncryptionOption(body) is 0x02 or null)
                throw new DataSourceException("Der Datenbankserver bietet keine Verschlüsselung an (TLS ist dort ausgeschaltet).");
            return tds;
        }

        private static byte? EncryptionOption(byte[] body)
        {
            for (var i = 0; i + 5 <= body.Length && body[i] != 0xFF; i += 5)
            {
                if (body[i] != 0x01) continue;
                var offset = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(i + 1));
                return offset < body.Length ? body[offset] : null;
            }
            return null;
        }

        private async Task WritePacketAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            do
            {
                var chunk = data[..Math.Min(MaxPayload, data.Length)];
                data = data[chunk.Length..];
                var packet = new byte[8 + chunk.Length];
                packet[0] = PreloginType;
                packet[1] = data.IsEmpty ? (byte)0x01 : (byte)0x00; // Ende der Nachricht
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
                packet[6] = _packetId++;
                chunk.CopyTo(packet.AsMemory(8));
                await net.WriteAsync(packet, ct).ConfigureAwait(false);
            } while (!data.IsEmpty);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_remaining == 0)
            {
                var header = new byte[8];
                await net.ReadExactlyAsync(header, ct).ConfigureAwait(false);
                _remaining = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)) - 8;
                if (_remaining < 0) throw new IOException("Ungültiges TDS-Paket.");
                if (_remaining == 0) return 0;
            }
            // SslStream wartet mit Lesevorgängen über 0 Byte auf Daten: kein Verbindungsende.
            if (buffer.IsEmpty) return 0;
            var n = await net.ReadAsync(buffer[..Math.Min(buffer.Length, _remaining)], ct).ConfigureAwait(false);
            if (n == 0) throw new IOException("Verbindung beim Handshake getrennt.");
            _remaining -= n;
            return n;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
            new(WritePacketAsync(buffer, ct));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override Task FlushAsync(CancellationToken ct) => net.FlushAsync(ct);

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, default).GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, default).GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>
/// Dem Zertifikat des Datenbankservers wird (noch) nicht vertraut: entweder ist noch keines gemerkt, oder der Server zeigt
/// ein anderes als das gemerkte (<see cref="Changed"/>). <see cref="Presented"/> ist das gezeigte Zertifikat, falls bekannt.
/// </summary>
public sealed class ServerCertificateException(byte[]? presented, bool changed) : DataSourceException(changed
    ? "Der Datenbankserver zeigt ein anderes Zertifikat als bisher. Das passiert, wenn das Zertifikat auf dem Server erneuert " +
      "wurde – oder wenn sich jemand dazwischenschaltet. Frag deinen Administrator, bevor du dem neuen vertraust."
    : "Dem Zertifikat des Datenbankservers wird auf diesem Gerät noch nicht vertraut. Füg den Verbindungscode ein oder vergleiche den Fingerabdruck.")
{
    public byte[]? Presented { get; } = presented;
    public bool Changed { get; } = changed;
    public string? Fingerprint => Presented is { } der ? ServerCertificates.Fingerprint(der) : null;
}

/// <summary>
/// Verbindungscode, wie ihn das Einrichtungsskript ausgibt oder ein Administrator weitergibt:
/// <c>itdesk://verbinden?typ=postgresql&amp;host=db01&amp;port=5432&amp;db=itdesk&amp;fp=&lt;SHA-256&gt;[&amp;user=anna]</c>.
/// Er ist kein Geheimnis – er enthält kein Passwort, nur wohin und welchem Zertifikat vertraut wird.
/// </summary>
public sealed record ConnectionCode(ServerKind Kind, string Host, int Port, string Database, string Fingerprint, string? User = null)
{
    public const string Prefix = "itdesk://verbinden?";

    public override string ToString() =>
        $"{Prefix}typ={(Kind == ServerKind.SqlServer ? "sqlserver" : "postgresql")}&host={Uri.EscapeDataString(Host)}&port={Port}" +
        $"&db={Uri.EscapeDataString(Database)}&fp={Fingerprint}" + (User is null ? "" : $"&user={Uri.EscapeDataString(User)}");

    public ServerProfile ToProfile(string user) => new(Host, Port, Database, user, TlsMode.Pinned, Kind);

    /// <summary>Code aus eingefügtem Text lesen (auch mit Leerzeichen, Zeilenumbrüchen oder Text drumherum).</summary>
    public static bool TryParse(string? text, out ConnectionCode code)
    {
        code = null!;
        if (text is null) return false;
        var start = text.IndexOf(Prefix, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return false;
        var end = start;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        var query = text[(start + Prefix.Length)..end];

        string? kind = null, host = null, port = null, db = null, fp = null, user = null;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) return false;
            string value;
            try { value = Uri.UnescapeDataString(part[(eq + 1)..]); }
            catch (UriFormatException) { return false; }
            switch (part[..eq].ToLowerInvariant())
            {
                case "typ": kind = value.ToLowerInvariant(); break;
                case "host": host = value.Trim(); break;
                case "port": port = value; break;
                case "db": db = value; break;
                case "fp": fp = ServerCertificates.Normalize(value); break;
                case "user": user = value.Trim().ToLowerInvariant(); break;
            }
        }
        var serverKind = kind switch { "postgresql" => ServerKind.PostgreSql, "sqlserver" => ServerKind.SqlServer, _ => (ServerKind?)null };
        if (serverKind is null || host is null || db is null || fp is not { Length: 64 }) return false;
        if (!System.Text.RegularExpressions.Regex.IsMatch(host, @"\A[A-Za-z0-9.:\-]{1,253}\z")) return false;
        if (!System.Text.RegularExpressions.Regex.IsMatch(db, @"\A[A-Za-z0-9_]{1,63}\z")) return false;
        if (!int.TryParse(port, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p) || p is < 1 or > 65535) return false;
        if (user is not null && !ServerProfile.IsValidLogin(user)) return false;
        code = new ConnectionCode(serverKind.Value, host, p, db, fp, user);
        return true;
    }
}
