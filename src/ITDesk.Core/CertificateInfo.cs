using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ITDesk.Core;

/// <summary>Angaben zu einem X.509-Zertifikat aus einem PEM-Block (Eintragstyp „Zertifikat“, Text in den Notizen).</summary>
public sealed record CertificateInfo(
    string Subject,
    string Issuer,
    DateTimeOffset NotBefore,
    DateTimeOffset NotAfter,
    IReadOnlyList<string> Names,
    string Sha256,
    string Pem)
{
    public const string Begin = "-----BEGIN CERTIFICATE-----";
    public const string End = "-----END CERTIFICATE-----";

    /// <summary>Ab so vielen Resttagen gilt ein Zertifikat als „läuft bald ab“.</summary>
    public const int WarnDays = 30;

    /// <summary>Erstes Zertifikat im Text (weitere Blöcke, z. B. Zwischenzertifikate, werden ignoriert); null, wenn keines lesbar ist.</summary>
    public static CertificateInfo? TryParse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var start = text.IndexOf(Begin, StringComparison.Ordinal);
        if (start < 0) return null;
        var end = text.IndexOf(End, start, StringComparison.Ordinal);
        if (end < 0) return null;
        var pem = text[start..(end + End.Length)];
        var base64 = new string(text[(start + Begin.Length)..end].Where(c => !char.IsWhiteSpace(c)).ToArray());
        try
        {
            using var cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(base64));
            var names = new List<string>();
            foreach (var ext in cert.Extensions)
            {
                if (ext is not X509SubjectAlternativeNameExtension san) continue;
                names.AddRange(san.EnumerateDnsNames());
                names.AddRange(san.EnumerateIPAddresses().Select(ip => ip.ToString()));
            }
            return new CertificateInfo(
                cert.Subject, cert.Issuer,
                new DateTimeOffset(cert.NotBefore.ToUniversalTime(), TimeSpan.Zero),
                new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero),
                names,
                Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256)),
                pem);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>Ganze Tage bis zum Ablauf (negativ = abgelaufen).</summary>
    public int DaysLeft(DateTimeOffset now) => (int)Math.Floor((NotAfter - now).TotalDays);

    public bool IsExpired(DateTimeOffset now) => now > NotAfter;

    public bool ExpiresSoon(DateTimeOffset now) => !IsExpired(now) && DaysLeft(now) < WarnDays;

    public string StatusText(DateTimeOffset now)
    {
        var until = NotAfter.ToLocalTime().ToString("d. MMMM yyyy", CultureInfo.GetCultureInfo("de-DE"));
        if (now < NotBefore) return $"Noch nicht gültig (ab {NotBefore.ToLocalTime().ToString("d. MMMM yyyy", CultureInfo.GetCultureInfo("de-DE"))}).";
        if (IsExpired(now)) return $"Abgelaufen am {until}.";
        var days = DaysLeft(now);
        return days switch
        {
            0 => $"Läuft heute ab ({until}).",
            1 => $"Läuft morgen ab ({until}).",
            _ => $"Gültig bis {until} – noch {days} Tage.",
        };
    }

    /// <summary>Fingerabdruck in Zweiergruppen (AB:CD:…).</summary>
    public string FingerprintText => string.Join(':', Sha256.Chunk(2).Select(c => new string(c)));
}
