using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ITDesk.Core.Tests;

public class CertificateInfoTests
{
    private static string MakePem(DateTimeOffset from, DateTimeOffset to)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=demo.example.test, O=Beispiel GmbH", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("demo.example.test");
        san.AddDnsName("www.example.test");
        san.AddIpAddress(IPAddress.Parse("10.0.0.5"));
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(from, to);
        return cert.ExportCertificatePem();
    }

    [Fact]
    public void Parses_Pem_From_Notes()
    {
        var now = DateTimeOffset.UtcNow;
        var pem = MakePem(now.AddDays(-1), now.AddDays(90));
        var info = CertificateInfo.TryParse("Webserver-Zertifikat\n\n" + pem + "\nweitere Notizen");

        Assert.NotNull(info);
        Assert.Contains("CN=demo.example.test", info.Subject);
        Assert.Equal(info.Subject, info.Issuer); // selbst signiert
        Assert.Equal(["demo.example.test", "www.example.test", "10.0.0.5"], info.Names);
        Assert.Equal(64, info.Sha256.Length);
        Assert.Equal(32, info.FingerprintText.Split(':').Length);
        Assert.StartsWith(CertificateInfo.Begin, info.Pem);
        Assert.EndsWith(CertificateInfo.End, info.Pem);
        Assert.InRange(info.DaysLeft(now), 89, 90);
        Assert.False(info.ExpiresSoon(now));
        Assert.StartsWith("Gültig bis", info.StatusText(now));
    }

    [Fact]
    public void Expiring_And_Expired()
    {
        var now = DateTimeOffset.UtcNow;
        var soon = CertificateInfo.TryParse(MakePem(now.AddDays(-10), now.AddDays(10)))!;
        Assert.True(soon.ExpiresSoon(now));
        var old = CertificateInfo.TryParse(MakePem(now.AddDays(-100), now.AddDays(-2)))!;
        Assert.True(old.IsExpired(now));
        Assert.False(old.ExpiresSoon(now));
        Assert.StartsWith("Abgelaufen", old.StatusText(now));
        var future = CertificateInfo.TryParse(MakePem(now.AddDays(5), now.AddDays(50)))!;
        Assert.StartsWith("Noch nicht gültig", future.StatusText(now));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("kein Zertifikat")]
    [InlineData("-----BEGIN CERTIFICATE-----\nnicht base64!\n-----END CERTIFICATE-----")]
    [InlineData("-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----")]
    [InlineData("-----BEGIN CERTIFICATE-----\nAAAA")]
    public void Garbage_Gives_Null(string? text) => Assert.Null(CertificateInfo.TryParse(text));
}
