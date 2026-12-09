using NSec.Cryptography;

namespace ITDesk.Crypto;

/// <summary>
/// Bestätigung des öffentlichen Schlüssels eines Benutzers durch einen Administrator (Ed25519-Signatur über Login und
/// Schlüssel). Vor dem Verpacken eines neuen Team-Schlüssels wird sie geprüft: Ein vom Datenbankbetreiber eingeschleuster
/// Schlüssel hat keine gültige – auch nicht, wenn ein entfernter Benutzer mit dem alten Team-Schlüssel mithilft, denn
/// unterschreiben kann nur ein Administrator aus dem geprüften <see cref="AdminLog"/>.
/// </summary>
public static class UserKeyProof
{
    private static readonly SignatureAlgorithm Ed25519 = SignatureAlgorithm.Ed25519;
    private static readonly byte[] Context = "itdesk-userkey:v2"u8.ToArray();

    /// <summary>Öffentlichen Schlüssel von <paramref name="login"/> bestätigen.</summary>
    public static byte[] Sign(UserPrivateKey admin, string login, ReadOnlySpan<byte> publicKey) => admin.Sign(Message(login, publicKey));

    /// <summary>Hat ein Administrator aus <paramref name="roster"/> diesen Schlüssel für diesen Login bestätigt?</summary>
    public static bool Check(AdminRoster roster, string? signer, byte[]? proof, string login, ReadOnlySpan<byte> publicKey)
    {
        if (signer is null || proof is null || roster.KeyOf(signer) is not { } key) return false;
        return PublicKey.TryImport(Ed25519, key, KeyBlobFormat.RawPublicKey, out var pub) && pub is not null
            && Ed25519.Verify(pub, Message(login, publicKey), proof);
    }

    private static byte[] Message(string login, ReadOnlySpan<byte> publicKey) =>
        [.. Context, .. AdminLog.Text(login.ToLowerInvariant()), .. publicKey];
}
