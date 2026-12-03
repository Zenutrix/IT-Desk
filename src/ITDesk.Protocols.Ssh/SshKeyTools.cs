using System.Security.Cryptography;
using System.Text;
using NSec.Cryptography;
using Renci.SshNet;

namespace ITDesk.Protocols.Ssh;

/// <summary>Angaben zu einem privaten Schlüssel (für die Schlüsselbibliothek).</summary>
public sealed record SshKeyDetails(string KeyType, string Fingerprint, string PublicKeyLine);

public sealed class SshKeyException(string message) : Exception(message);

/// <summary>Private SSH-Schlüssel prüfen und neue Ed25519-Schlüssel erzeugen.</summary>
public static class SshKeyTools
{
    private const string PemHeader = "-----BEGIN OPENSSH PRIVATE KEY-----";
    private const string PemFooter = "-----END OPENSSH PRIVATE KEY-----";

    /// <summary>Liest einen privaten Schlüssel (OpenSSH, PEM, PuTTY-PPK) und liefert Typ, Fingerabdruck und öffentlichen Schlüssel.</summary>
    /// <exception cref="SshKeyException">Format unbekannt oder Passphrase falsch.</exception>
    public static SshKeyDetails Inspect(string privateKey, string? passphrase, string? comment = null)
    {
        if (string.IsNullOrWhiteSpace(privateKey)) throw new SshKeyException("Kein Schlüssel angegeben.");
        if (privateKey.Contains("ssh-") && !privateKey.Contains("PRIVATE KEY") && !privateKey.Contains("PuTTY-User-Key-File"))
            throw new SshKeyException("Das ist ein öffentlicher Schlüssel – bitte den privaten Schlüssel verwenden.");
        try
        {
            using var file = Load(privateKey, passphrase);
            var alg = file.HostKeyAlgorithms.First();
            var blob = alg.Data;
            var type = SshAgent.KeyTypeOf(blob);
            var fp = "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
            var line = $"{type} {Convert.ToBase64String(blob)}{(string.IsNullOrWhiteSpace(comment) ? "" : " " + comment.Trim())}";
            return new SshKeyDetails(type, fp, line);
        }
        catch (Renci.SshNet.Common.SshPassPhraseNullOrEmptyException)
        {
            throw new SshKeyException("Der Schlüssel ist mit einer Passphrase geschützt – bitte Passphrase eingeben.");
        }
        catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or InvalidOperationException or ArgumentException or FormatException or CryptographicException or NotSupportedException)
        {
            throw new SshKeyException(ex.Message.Contains("passphrase", StringComparison.OrdinalIgnoreCase)
                ? "Die Passphrase ist falsch."
                : $"Der Schlüssel kann nicht gelesen werden: {ex.Message}");
        }
    }

    /// <summary>SSH.NET-Schlüsselquelle aus dem gespeicherten Text.</summary>
    public static PrivateKeyFile Load(string privateKey, string? passphrase)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(privateKey.Replace("\r\n", "\n").Trim() + "\n"));
        return string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, passphrase);
    }

    /// <summary>Neuen Ed25519-Schlüssel im OpenSSH-Format erzeugen (unverschlüsselt – geschützt wird er durch die Datenquelle).</summary>
    public static string GenerateEd25519(string comment)
    {
        var algorithm = SignatureAlgorithm.Ed25519;
        using var key = Key.Create(algorithm, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
        var seed = key.Export(KeyBlobFormat.RawPrivateKey);
        var pub = key.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        try
        {
            var pubBlob = new SshAgent.Writer();
            pubBlob.String("ssh-ed25519");
            pubBlob.Bytes(pub);

            var check = (uint)RandomNumberGenerator.GetInt32(int.MaxValue);
            var priv = new SshAgent.Writer();
            priv.UInt32(check);
            priv.UInt32(check);
            priv.String("ssh-ed25519");
            priv.Bytes(pub);
            priv.Bytes([.. seed, .. pub]);
            priv.String(comment);
            var body = priv.ToArray();
            var padded = new byte[(body.Length + 7) / 8 * 8];
            body.CopyTo(padded, 0);
            for (var i = body.Length; i < padded.Length; i++) padded[i] = (byte)(i - body.Length + 1);

            var outer = new SshAgent.Writer();
            foreach (var b in "openssh-key-v1\0"u8) outer.Byte(b);
            outer.String("none");
            outer.String("none");
            outer.Bytes([]);
            outer.UInt32(1);
            outer.Bytes(pubBlob.ToArray());
            outer.Bytes(padded);
            Array.Clear(padded);
            Array.Clear(body);

            var b64 = Convert.ToBase64String(outer.ToArray());
            var sb = new StringBuilder(PemHeader).Append('\n');
            for (var i = 0; i < b64.Length; i += 70) sb.Append(b64, i, Math.Min(70, b64.Length - i)).Append('\n');
            return sb.Append(PemFooter).Append('\n').ToString();
        }
        finally
        {
            Array.Clear(seed);
        }
    }
}
