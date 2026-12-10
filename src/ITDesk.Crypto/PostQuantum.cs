using System.Security.Cryptography;
using NSec.Cryptography;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace ITDesk.Crypto;

/// <summary>
/// ML-KEM-768 (FIPS 203) über BouncyCastle. Private Schlüssel werden nur als 64-Byte-Seed (d ‖ z) gespeichert und beim
/// Entsperren daraus neu erzeugt. Anders als die libsodium-Schlüssel liegen sie dabei im verwalteten Speicher.
/// </summary>
internal static class MlKem
{
    public static readonly MLKemParameters Parameters = MLKemParameters.ml_kem_768;
    public const int PublicKeySize = 1184;
    public const int CiphertextSize = 1088;
    public const int SeedSize = 64;

    public static (byte[] PublicKey, byte[] Seed) Generate()
    {
        var generator = new MLKemKeyPairGenerator();
        generator.Init(new MLKemKeyGenerationParameters(new SecureRandom(), Parameters));
        var pair = generator.GenerateKeyPair();
        var priv = (MLKemPrivateKeyParameters)pair.Private;
        return (((MLKemPublicKeyParameters)pair.Public).GetEncoded(), priv.GetSeed() ?? throw new CryptographicException("ML-KEM-Seed fehlt."));
    }

    public static MLKemPrivateKeyParameters FromSeed(ReadOnlySpan<byte> seed) =>
        seed.Length == SeedSize ? MLKemPrivateKeyParameters.FromSeed(Parameters, seed.ToArray()) : throw new CryptographicException("Ungültiger ML-KEM-Seed.");

    public static byte[] PublicKeyOf(MLKemPrivateKeyParameters key) => key.GetPublicKey().GetEncoded();

    /// <summary>Liefert <c>null</c>, wenn der öffentliche Schlüssel ungültig ist (Längen- und Modulus-Prüfung nach FIPS 203).</summary>
    public static (byte[] Ciphertext, byte[] Secret)? Encapsulate(ReadOnlySpan<byte> publicKey)
    {
        if (publicKey.Length != PublicKeySize) return null;
        MLKemPublicKeyParameters pub;
        try { pub = MLKemPublicKeyParameters.FromEncoding(Parameters, publicKey.ToArray()); }
        catch (ArgumentException) { return null; }
        var encapsulator = new MLKemEncapsulator(Parameters);
        encapsulator.Init(pub);
        var ciphertext = new byte[encapsulator.EncapsulationLength];
        var secret = new byte[encapsulator.SecretLength];
        encapsulator.Encapsulate(ciphertext, 0, ciphertext.Length, secret, 0, secret.Length);
        return (ciphertext, secret);
    }

    /// <summary>Implizite Zurückweisung: Ein veränderter Chiffretext liefert ein zufälliges Geheimnis, kein Fehler.</summary>
    public static byte[] Decapsulate(MLKemPrivateKeyParameters key, ReadOnlySpan<byte> ciphertext)
    {
        var decapsulator = new MLKemDecapsulator(Parameters);
        decapsulator.Init(key);
        var secret = new byte[decapsulator.SecretLength];
        decapsulator.Decapsulate(ciphertext.ToArray(), 0, ciphertext.Length, secret, 0, secret.Length);
        return secret;
    }
}

/// <summary>ML-DSA-65 (FIPS 204) über BouncyCastle, hedged (randomisiert). Gespeichert wird nur der 32-Byte-Seed.</summary>
internal static class MlDsa
{
    public static readonly MLDsaParameters Parameters = MLDsaParameters.ml_dsa_65;
    public const int PublicKeySize = 1952;
    public const int SignatureSize = 3309;
    public const int SeedSize = 32;

    public static (byte[] PublicKey, byte[] Seed) Generate()
    {
        var generator = new MLDsaKeyPairGenerator();
        generator.Init(new MLDsaKeyGenerationParameters(new SecureRandom(), Parameters));
        var pair = generator.GenerateKeyPair();
        var priv = (MLDsaPrivateKeyParameters)pair.Private;
        return (((MLDsaPublicKeyParameters)pair.Public).GetEncoded(), priv.GetSeed() ?? throw new CryptographicException("ML-DSA-Seed fehlt."));
    }

    public static MLDsaPrivateKeyParameters FromSeed(ReadOnlySpan<byte> seed) =>
        seed.Length == SeedSize ? MLDsaPrivateKeyParameters.FromSeed(Parameters, seed.ToArray()) : throw new CryptographicException("Ungültiger ML-DSA-Seed.");

    public static byte[] PublicKeyOf(MLDsaPrivateKeyParameters key) => key.GetPublicKey().GetEncoded();

    public static byte[] Sign(MLDsaPrivateKeyParameters key, ReadOnlySpan<byte> message)
    {
        var signer = new MLDsaSigner(Parameters, deterministic: false);
        signer.Init(true, new Org.BouncyCastle.Crypto.Parameters.ParametersWithRandom(key, new SecureRandom()));
        signer.BlockUpdate(message);
        return signer.GenerateSignature();
    }

    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeySize || signature.Length != SignatureSize) return false;
        try
        {
            var verifier = new MLDsaSigner(Parameters, deterministic: false);
            verifier.Init(false, MLDsaPublicKeyParameters.FromEncoding(Parameters, publicKey.ToArray()));
            verifier.BlockUpdate(message);
            return verifier.VerifySignature(signature.ToArray());
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>
/// Signaturschlüssel und Signaturen im klassischen (Ed25519) oder hybriden Format (Ed25519 + ML-DSA-65).
/// <list type="bullet">
/// <item>Klassisch (Bestand): öffentlicher Schlüssel 32 Byte, Signatur 64 Byte über die Nachricht.</item>
/// <item>Hybrid: öffentlicher Schlüssel <c>0x02 ‖ Ed25519 (32) ‖ ML-DSA-65 (1952)</c>, Signatur
///   <c>0x02 ‖ Ed25519 (64) ‖ ML-DSA-65 (3309)</c>. Beide Teile unterschreiben <c>Kennung ‖ SHA-256(Schlüssel) ‖ Nachricht</c>
///   und müssen stimmen. Durch die Kennung ist der Ed25519-Teil einer Hybridsignatur keine gültige klassische Signatur.</item>
/// </list>
/// Welches Format gilt, bestimmt immer der geprüfte öffentliche Schlüssel (aus dem Administrator-Log), nie die Signatur:
/// Wer einmal einen hybriden Schlüssel hat, kann nicht mit einer klassischen Signatur nachgeahmt werden.
/// </summary>
public static class HybridSignature
{
    public const byte Version = 2;
    public const int ClassicKeySize = 32;
    public const int HybridKeySize = 1 + 32 + MlDsa.PublicKeySize;
    public const int HybridSignatureSize = 1 + 64 + MlDsa.SignatureSize;
    private static readonly SignatureAlgorithm Ed25519 = SignatureAlgorithm.Ed25519;
    private static readonly byte[] Label = "itdesk-hybrid-sig:v1"u8.ToArray();

    public static bool IsHybridKey(ReadOnlySpan<byte> publicKey) => publicKey.Length == HybridKeySize && publicKey[0] == Version;

    public static bool IsValidKey(ReadOnlySpan<byte> publicKey) => publicKey.Length == ClassicKeySize || IsHybridKey(publicKey);

    /// <summary>Ed25519-Teil eines Schlüssels (bei klassischen Schlüsseln der Schlüssel selbst).</summary>
    public static ReadOnlySpan<byte> Ed25519Part(ReadOnlySpan<byte> publicKey) => IsHybridKey(publicKey) ? publicKey.Slice(1, 32) : publicKey;

    /// <summary>Prüft eine Signatur im Format des Schlüssels. Hybrid: nur gültig, wenn beide Teile stimmen.</summary>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length == ClassicKeySize)
            return signature.Length == 64 && VerifyEd25519(publicKey, message, signature);
        if (!IsHybridKey(publicKey) || signature.Length != HybridSignatureSize || signature[0] != Version) return false;
        var labeled = Labeled(publicKey, message);
        var ed = VerifyEd25519(publicKey.Slice(1, 32), labeled, signature.Slice(1, 64));
        var pq = MlDsa.Verify(publicKey[33..], labeled, signature[65..]);
        return ed & pq;
    }

    internal static byte[] Labeled(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message) =>
        [.. Label, .. SHA256.HashData(publicKey), .. message];

    private static bool VerifyEd25519(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
        PublicKey.TryImport(Ed25519, publicKey, KeyBlobFormat.RawPublicKey, out var pub) && pub is not null && Ed25519.Verify(pub, message, signature);
}
