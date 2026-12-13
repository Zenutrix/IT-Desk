using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ITDesk.Data.Server;

namespace ITDesk.Core.Tests;

/// <summary>Zertifikat per Fingerabdruck anheften: Verbindungscode, Abruf vom Server, gemerkte Zertifikate.</summary>
public sealed class ServerCertificateTests
{
    private static readonly string Fp = string.Concat(Enumerable.Repeat("AB12", 16));

    public ServerCertificateTests() => ServerTestEnvironment.Init();

    [Fact]
    public void Connection_code_roundtrips()
    {
        var code = new ConnectionCode(ServerKind.PostgreSql, "db01.firma.local", 5432, "itdesk", Fp);
        Assert.True(ConnectionCode.TryParse(code.ToString(), out var parsed));
        Assert.Equal(code, parsed);

        var invite = new ConnectionCode(ServerKind.SqlServer, "10.0.0.5", 1433, "itdesk", Fp, "anna");
        Assert.True(ConnectionCode.TryParse(invite.ToString(), out var p2));
        Assert.Equal(invite, p2);
        Assert.Contains("user=anna", invite.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Connection_code_accepts_openssl_fingerprint_and_surrounding_text()
    {
        var colons = string.Join(':', Enumerable.Range(0, 32).Select(i => "ab"));
        var text = $"  Verbindungscode:\n itdesk://verbinden?typ=postgresql&host=db01&port=5432&db=itdesk&fp={colons}  \n";
        Assert.True(ConnectionCode.TryParse(text, out var code));
        Assert.Equal(string.Concat(Enumerable.Repeat("AB", 32)), code.Fingerprint);
        Assert.Equal("db01", code.Host);
    }

    [Theory]
    [InlineData("itdesk://verbinden?typ=postgresql&host=db01&port=5432&db=itdesk")]                  // kein Fingerabdruck
    [InlineData("itdesk://verbinden?typ=postgresql&host=db01&port=99999&db=itdesk&fp=AB")]           // Port, Fingerabdruck
    [InlineData("itdesk://verbinden?typ=oracle&host=db01&port=1521&db=itdesk&fp=" + "AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12")]
    [InlineData("itdesk://verbinden?typ=postgresql&host=db01;rm&port=5432&db=itdesk&fp=" + "AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12")]
    [InlineData("postgresql://anna@db01:5432/itdesk")]
    public void Connection_code_rejects_invalid_input(string text) => Assert.False(ConnectionCode.TryParse(text, out _));

    [Fact]
    public void Fingerprint_is_sha256_of_the_certificate()
    {
        var der = RandomNumberGenerator.GetBytes(300);
        var fp = ServerCertificates.Fingerprint(der);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(der)), fp);
        Assert.Equal(16, ServerCertificates.Format(fp).Split(' ').Length);
        Assert.True(ServerCertificates.Matches(fp, ServerCertificates.Format(fp).ToLowerInvariant()));
        Assert.True(ServerCertificates.Matches(fp, string.Join(':', fp.Chunk(2).Select(c => new string(c)))));
        Assert.False(ServerCertificates.Matches(fp, Fp));
    }

    [Fact]
    public void Trusted_certificate_is_kept_per_server_not_per_user()
    {
        var p = new ServerProfile($"pin-{Guid.NewGuid():N}.test", 5432, "itdesk", "anna", TlsMode.Pinned);
        Assert.Null(ServerCertificates.Load(p));
        var der = RandomNumberGenerator.GetBytes(200);
        ServerCertificates.Trust(p, der);
        Assert.Equal(der, ServerCertificates.Load(p with { Username = "bernd", Database = "anders" }));
        Assert.Null(ServerCertificates.Load(p with { Port = 5433 }));
        Assert.Null(ServerCertificates.Load(p with { Kind = ServerKind.SqlServer }));
        ServerCertificates.Forget(p);
        Assert.Null(ServerCertificates.Load(p));
    }

    [Fact]
    public void PostgreSql_connection_needs_a_trusted_certificate_first()
    {
        var p = new ServerProfile($"pin-{Guid.NewGuid():N}.test", 5432, "itdesk", "anna", TlsMode.Pinned);
        var ex = Assert.Throws<ServerCertificateException>(() => ITDesk.Data.PostgreSql.PgProvider.Instance.CreateBackend(p, "x", "test"));
        Assert.False(ex.Changed);
    }

    [Fact]
    public void Pinned_profile_keeps_its_mode_in_the_location()
    {
        var p = new ServerProfile("db01", 5432, "itdesk", "anna", TlsMode.Pinned);
        Assert.Contains("tls=pinned", p.ToLocation(), StringComparison.Ordinal);
        Assert.True(ServerProfile.TryParse(p.ToLocation(), out var back));
        Assert.Equal(p, back);
    }

    [Fact]
    public async Task Certificate_of_a_PostgreSql_server_is_fetched_without_login()
    {
        using var cert = SelfSigned();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var request = new byte[8];
            await stream.ReadExactlyAsync(request);
            Assert.Equal(new byte[] { 0, 0, 0, 8, 0x04, 0xD2, 0x16, 0x2F }, request); // SSLRequest
            await stream.WriteAsync("S"u8.ToArray());
            using var ssl = new SslStream(stream);
            await ssl.AuthenticateAsServerAsync(cert);
        });

        var der = await ServerCertificates.FetchAsync(new ServerProfile("127.0.0.1", port, "itdesk", "anna", TlsMode.Pinned));
        Assert.Equal(cert.RawData, der);
        await server;
    }

    [Fact]
    public async Task Server_without_TLS_is_reported_clearly()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            await stream.ReadExactlyAsync(new byte[8]);
            await stream.WriteAsync("N"u8.ToArray());
        });
        var ex = await Assert.ThrowsAsync<DataSourceException>(() =>
            ServerCertificates.FetchAsync(new ServerProfile("127.0.0.1", port, "itdesk", "anna", TlsMode.Pinned)));
        Assert.Contains("keine Verschlüsselung", ex.Message, StringComparison.Ordinal);
        await server;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PostgreSql_driver_accepts_only_the_pinned_certificate(bool pinMatches)
    {
        // Npgsql mit SslMode.Require prüft sonst gar nichts: Der Rückruf muss tatsächlich greifen.
        using var cert = SelfSigned();
        using var other = SelfSigned();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            // Wie PostgreSQL: GSSENCRequest (…16 30) ablehnen, SSLRequest (…16 2F) annehmen.
            // Npgsql darf dafür neu verbinden; bewertet wird der erste TLS-Handshake.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var request = new byte[8];
                try
                {
                    do
                    {
                        await stream.ReadExactlyAsync(request);
                        await stream.WriteAsync(request[7] == 0x2F ? "S"u8.ToArray() : "N"u8.ToArray());
                    } while (request[7] != 0x2F);
                }
                catch (EndOfStreamException) { continue; }
                using var ssl = new SslStream(stream);
                try { await ssl.AuthenticateAsServerAsync(cert); }
                catch (Exception) { /* Client hat abgebrochen */ }
                return;
            }
        });

        var p = new ServerProfile("127.0.0.1", port, "itdesk", "anna", TlsMode.Pinned);
        ServerCertificates.Trust(p, pinMatches ? cert.RawData : other.RawData);
        try
        {
            await using var backend = ITDesk.Data.PostgreSql.PgProvider.Instance.CreateBackend(p, "x", "test");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            // Der Testserver spricht nach TLS kein PostgreSQL: Verbinden schlägt so oder so fehl.
            // Entscheidend ist, ob der Client das Zertifikat abgelehnt hat (bei TLS 1.3 merkt der Server das zu spät).
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => backend.OpenAsync(cts.Token));
            var rejected = false;
            for (Exception? e = ex; e is not null; e = e.InnerException)
                rejected |= e is System.Security.Authentication.AuthenticationException;
            Assert.Equal(!pinMatches, rejected);
            await server.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { ServerCertificates.Forget(p); }
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=itdesk-test", key, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Unter Windows braucht SslStream einen exportierbaren Schlüssel.
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }
}
