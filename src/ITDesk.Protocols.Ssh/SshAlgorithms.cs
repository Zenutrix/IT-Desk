using System.Numerics;
using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Security;
using Renci.SshNet.Security.Cryptography;

namespace ITDesk.Protocols.Ssh;

/// <summary>
/// Auswahl der SSH-Verfahren. Standard: nur moderne Verfahren. Für alte Geräte (Switches, Router, Embedded)
/// lassen sich pro Sitzung ältere Verfahren erlauben – darunter auch hmac-md5 und ssh-dss, die SSH.NET selbst nicht mehr kennt.
/// </summary>
public static class SshAlgorithms
{
    /// <summary>Schlüsseltausch mit SHA-1 bzw. zu kleiner Gruppe.</summary>
    public static readonly IReadOnlyList<string> LegacyKeyExchange =
        ["diffie-hellman-group-exchange-sha1", "diffie-hellman-group14-sha1", "diffie-hellman-group1-sha1"];

    /// <summary>Host-Schlüssel mit SHA-1-Signatur (ssh-rsa) bzw. DSA.</summary>
    public static readonly IReadOnlyList<string> LegacyHostKeys = ["ssh-rsa-cert-v01@openssh.com", "ssh-rsa", "ssh-dss"];

    /// <summary>CBC-Modus und 3DES.</summary>
    public static readonly IReadOnlyList<string> LegacyCiphers = ["aes128-cbc", "aes192-cbc", "aes256-cbc", "3des-cbc"];

    /// <summary>Prüfsummen mit SHA-1 bzw. MD5.</summary>
    public static readonly IReadOnlyList<string> LegacyMacs = ["hmac-sha1", "hmac-sha1-etm@openssh.com", "hmac-md5"];

    /// <summary>Verfahren der Verbindung festlegen: ohne <paramref name="allowLegacy"/> nur moderne, sonst zusätzlich die alten (ans Ende, also nachrangig).</summary>
    public static void Apply(ConnectionInfo info, bool allowLegacy)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (!allowLegacy)
        {
            foreach (var name in LegacyKeyExchange) info.KeyExchangeAlgorithms.Remove(name);
            foreach (var name in LegacyHostKeys) info.HostKeyAlgorithms.Remove(name);
            foreach (var name in LegacyCiphers) info.Encryptions.Remove(name);
            foreach (var name in LegacyMacs) info.HmacAlgorithms.Remove(name);
            return;
        }
        // Von SSH.NET nicht mehr mitgeliefert: selbst ergänzen.
        info.HmacAlgorithms.TryAdd("hmac-md5", new HashInfo(16 * 8, key => new HMACMD5(key), isEncryptThenMAC: false));
        info.HostKeyAlgorithms.TryAdd("ssh-dss", data => new KeyHostAlgorithm("ssh-dss", new DsaHostKey(new SshKeyData(data))));
    }

    /// <summary>Fehlermeldung von SSH.NET, wenn Client und Server kein gemeinsames Verfahren finden.</summary>
    public static bool IsNegotiationFailure(Exception ex) =>
        ex.Message.Contains("matching", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("algorithm", StringComparison.OrdinalIgnoreCase);
}

/// <summary>DSA-Host-Schlüssel (ssh-dss, FIPS 186-2, SHA-1) – nur zum Prüfen der Server-Signatur.</summary>
public sealed class DsaHostKey : Key
{
    private readonly BigInteger[] _public;
    private DsaHostSignature? _signature;

    public DsaHostKey(SshKeyData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Keys.Length != 4) throw new ArgumentException("Ungültiger DSA-Schlüssel.", nameof(data));
        _public = data.Keys; // p, q, g, y
    }

    public override BigInteger[] Public => _public;

    public override int KeyLength => (int)_public[0].GetBitLength();

    protected override DigitalSignature DigitalSignature => _signature ??= new DsaHostSignature(_public);

    public override string ToString() => "ssh-dss";
}

/// <summary>Prüft DSA-Signaturen im SSH-Format (r und s je 20 Byte, über SHA-1).</summary>
public sealed class DsaHostSignature(BigInteger[] pqgy) : DigitalSignature
{
    public override bool Verify(byte[] input, byte[] signature)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(signature);
        if (signature.Length != 40) return false;
        var p = Unsigned(pqgy[0]);
        var parameters = new DSAParameters
        {
            P = p,
            Q = Unsigned(pqgy[1], 20),
            G = Unsigned(pqgy[2], p.Length),
            Y = Unsigned(pqgy[3], p.Length),
        };
        try
        {
            using var dsa = DSA.Create(parameters);
            return dsa.VerifyData(input, signature, HashAlgorithmName.SHA1, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public override byte[] Sign(byte[] input) => throw new NotSupportedException("DSA wird nur zum Prüfen von Server-Schlüsseln unterstützt.");

    /// <summary>Vorzeichenlos, Big-Endian, links mit Nullen auf <paramref name="length"/> Byte aufgefüllt.</summary>
    private static byte[] Unsigned(BigInteger value, int length = 0)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length >= length) return bytes;
        var padded = new byte[length];
        bytes.CopyTo(padded, length - bytes.Length);
        return padded;
    }
}
