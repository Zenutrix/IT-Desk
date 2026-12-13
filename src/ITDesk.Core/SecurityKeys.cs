using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace ITDesk.Core;

/// <summary>Ein registrierter FIDO2-Sicherheitsschlüssel (z. B. YubiKey) oder Windows Hello.</summary>
public sealed class SecurityKeyInfo
{
    /// <summary>Kennung des Schlüssels beim Authenticator (Base64).</summary>
    public string CredentialId { get; set; } = "";

    /// <summary>Öffentlicher P-256-Schlüssel, X und Y hintereinander (Base64, 64 Byte).</summary>
    public string PublicKey { get; set; } = "";

    /// <summary>Zuletzt gesehener Signaturzähler – erkennt geklonte Schlüssel und wiederholte Antworten.</summary>
    public uint SignCount { get; set; }

    public string Name { get; set; } = "";

    public DateTimeOffset Added { get; set; }
}

public sealed class SecurityKeyException(string message) : Exception(message);

/// <summary>
/// Prüflogik für FIDO2-Sicherheitsschlüssel als zweiten Faktor beim Start. Die Abfrage des Schlüssels selbst macht
/// das Betriebssystem (Windows: webauthn.dll); hier wird nur geprüft, was zurückkommt. Nur ES256 (P-256), das jeder
/// FIDO2-Schlüssel beherrscht.
/// </summary>
public static class SecurityKeys
{
    /// <summary>Kennung der „Relying Party“. Fest, damit registrierte Schlüssel über Updates hinweg gültig bleiben.</summary>
    public const string RpId = "it-desk.local";

    public const int CoseAlgEs256 = -7;

    private const byte FlagUserPresent = 0x01;
    private const byte FlagAttestedData = 0x40;

    public static byte[] NewChallenge() => RandomNumberGenerator.GetBytes(32);

    /// <summary>clientDataJSON wie im Browser; der Schlüssel signiert dessen Hash, also auch die Zufalls-Challenge.</summary>
    public static byte[] ClientData(byte[] challenge, bool create = false)
    {
        ArgumentNullException.ThrowIfNull(challenge);
        var type = create ? "webauthn.create" : "webauthn.get";
        return Encoding.UTF8.GetBytes(
            $"{{\"type\":\"{type}\",\"challenge\":\"{Base64Url(challenge)}\",\"origin\":\"https://{RpId}\",\"crossOrigin\":false}}");
    }

    /// <summary>Liest den öffentlichen Schlüssel aus den Authenticator-Daten einer Registrierung.</summary>
    public static SecurityKeyInfo ParseRegistration(byte[] authenticatorData, byte[] credentialId, string name)
    {
        ArgumentNullException.ThrowIfNull(authenticatorData);
        ArgumentNullException.ThrowIfNull(credentialId);
        ReadOnlySpan<byte> data = authenticatorData;
        CheckHeader(data);
        if ((data[32] & FlagAttestedData) == 0) throw new SecurityKeyException("Der Schlüssel hat keine Anmeldedaten geliefert.");
        if (data.Length < 55) throw new SecurityKeyException("Antwort des Schlüssels ist zu kurz.");
        var idLength = BinaryPrimitives.ReadUInt16BigEndian(data[53..]);
        if (data.Length < 55 + idLength) throw new SecurityKeyException("Antwort des Schlüssels ist zu kurz.");
        if (!data.Slice(55, idLength).SequenceEqual(credentialId))
            throw new SecurityKeyException("Die Schlüsselkennung passt nicht zur Antwort.");

        var cose = data[(55 + idLength)..];
        var map = Cbor.ReadIntMap(ref cose);
        if (!map.TryGetValue(1, out var kty) || kty is not 2L
            || !map.TryGetValue(3, out var alg) || alg is not (long)CoseAlgEs256
            || !map.TryGetValue(-1, out var crv) || crv is not 1L
            || !map.TryGetValue(-2, out var x) || x is not byte[] { Length: 32 } xb
            || !map.TryGetValue(-3, out var y) || y is not byte[] { Length: 32 } yb)
            throw new SecurityKeyException("Der Schlüssel nutzt ein nicht unterstütztes Verfahren (erwartet: ES256).");

        // Liegt der Punkt auf der Kurve? Import scheitert sonst.
        using (ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = xb, Y = yb } })) { }

        return new SecurityKeyInfo
        {
            CredentialId = Convert.ToBase64String(credentialId),
            PublicKey = Convert.ToBase64String([.. xb, .. yb]),
            SignCount = BinaryPrimitives.ReadUInt32BigEndian(data[33..]),
            Name = string.IsNullOrWhiteSpace(name) ? "Sicherheitsschlüssel" : name.Trim(),
            Added = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>
    /// Prüft eine Anmeldung: bekannter Schlüssel, richtige Relying Party, Benutzer anwesend, gültige Signatur über
    /// Authenticator-Daten und clientDataJSON, steigender Zähler. Bei Erfolg wird der Zähler in <paramref name="config"/>
    /// aktualisiert; die Einstellungen müssen dann gespeichert werden.
    /// </summary>
    public static bool Accept(TwoFactorConfig config, byte[] credentialId, byte[] authenticatorData, byte[] clientDataJson, byte[] signature)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (credentialId is null || authenticatorData is null || clientDataJson is null || signature is null) return false;
        var id = Convert.ToBase64String(credentialId);
        var key = config.SecurityKeys.Find(k => k.CredentialId == id);
        if (key is null || authenticatorData.Length < 37) return false;
        try { CheckHeader(authenticatorData); }
        catch (SecurityKeyException) { return false; }

        var publicKey = Convert.FromBase64String(key.PublicKey);
        if (publicKey.Length != 64) return false;
        using var ecdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = publicKey[..32], Y = publicKey[32..] },
        });
        byte[] signed = [.. authenticatorData, .. SHA256.HashData(clientDataJson)];
        if (!ecdsa.VerifyData(signed, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) return false;

        var count = BinaryPrimitives.ReadUInt32BigEndian(authenticatorData.AsSpan(33));
        // Zähler 0 auf beiden Seiten: Authenticator ohne Zähler. Sonst muss er steigen.
        if ((count != 0 || key.SignCount != 0) && count <= key.SignCount) return false;
        key.SignCount = count;
        return true;
    }

    private static void CheckHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 37) throw new SecurityKeyException("Antwort des Schlüssels ist zu kurz.");
        if (!CryptographicOperations.FixedTimeEquals(data[..32], SHA256.HashData(Encoding.UTF8.GetBytes(RpId))))
            throw new SecurityKeyException("Die Antwort gehört nicht zu IT-Desk.");
        if ((data[32] & FlagUserPresent) == 0) throw new SecurityKeyException("Der Schlüssel wurde nicht berührt.");
    }

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Gerade genug CBOR für einen COSE-Schlüssel: Map mit Ganzzahl-Schlüsseln und Ganzzahl- oder Byte-Werten.</summary>
    private static class Cbor
    {
        public static Dictionary<long, object> ReadIntMap(ref ReadOnlySpan<byte> s)
        {
            var (major, count) = Head(ref s);
            if (major != 5 || count > 32) throw Bad();
            var map = new Dictionary<long, object>();
            for (var i = 0UL; i < count; i++)
            {
                var k = ReadValue(ref s) as long? ?? throw Bad();
                map[k] = ReadValue(ref s);
            }
            return map;
        }

        private static object ReadValue(ref ReadOnlySpan<byte> s)
        {
            var (major, arg) = Head(ref s);
            switch (major)
            {
                case 0: return (long)arg;
                case 1: return -1 - (long)arg;
                case 2:
                    if (arg > (ulong)s.Length) throw Bad();
                    var bytes = s[..(int)arg].ToArray();
                    s = s[(int)arg..];
                    return bytes;
                default: throw Bad();
            }
        }

        private static (int Major, ulong Arg) Head(ref ReadOnlySpan<byte> s)
        {
            if (s.IsEmpty) throw Bad();
            var b = s[0];
            s = s[1..];
            var info = b & 0x1F;
            ulong arg;
            switch (info)
            {
                case < 24: arg = (ulong)info; break;
                case 24: if (s.Length < 1) throw Bad(); arg = s[0]; s = s[1..]; break;
                case 25: if (s.Length < 2) throw Bad(); arg = BinaryPrimitives.ReadUInt16BigEndian(s); s = s[2..]; break;
                case 26: if (s.Length < 4) throw Bad(); arg = BinaryPrimitives.ReadUInt32BigEndian(s); s = s[4..]; break;
                default: throw Bad();
            }
            return (b >> 5, arg);
        }

        private static SecurityKeyException Bad() => new("Der öffentliche Schlüssel ist nicht lesbar.");
    }
}
