using NSec.Cryptography;

namespace ITDesk.Crypto;

/// <summary>
/// Ed25519-Signaturen für Release-Manifeste. Der geheime Schlüssel bleibt beim Release-Verantwortlichen
/// (offline bzw. Hardware-Token); in der App steckt nur der öffentliche Schlüssel.
/// </summary>
public static class UpdateSigning
{
    private static readonly SignatureAlgorithm Algorithm = SignatureAlgorithm.Ed25519;

    /// <summary>Neues Schlüsselpaar (Base64, roh 32 Byte).</summary>
    public static (string PrivateKey, string PublicKey) GenerateKeyPair()
    {
        using var key = Key.Create(Algorithm, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
        return (Convert.ToBase64String(key.Export(KeyBlobFormat.RawPrivateKey)), Convert.ToBase64String(key.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
    }

    public static byte[] Sign(string privateKeyBase64, byte[] data)
    {
        using var key = Key.Import(Algorithm, Convert.FromBase64String(privateKeyBase64.Trim()), KeyBlobFormat.RawPrivateKey);
        return Algorithm.Sign(key, data);
    }

    /// <summary>Signatur prüfen; <paramref name="signature"/> darf roh (64 Byte) oder Base64-Text sein.</summary>
    public static bool Verify(string publicKeyBase64, byte[] data, byte[] signature)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(publicKeyBase64)) return false;
            var raw = signature.Length == 64 ? signature : Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(signature).Trim());
            if (!PublicKey.TryImport(Algorithm, Convert.FromBase64String(publicKeyBase64.Trim()), KeyBlobFormat.RawPublicKey, out var pub) || pub is null)
                return false;
            return Algorithm.Verify(pub, data, raw);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
