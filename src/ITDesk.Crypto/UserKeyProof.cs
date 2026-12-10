namespace ITDesk.Crypto;

/// <summary>
/// Bestätigung der öffentlichen Schlüssel eines Benutzers durch einen Administrator (Signatur über Login und Schlüssel).
/// Vor dem Verpacken eines neuen Team-Schlüssels wird sie geprüft: Ein vom Datenbankbetreiber eingeschleuster
/// Schlüssel hat keine gültige – auch nicht, wenn ein entfernter Benutzer mit dem alten Team-Schlüssel mithilft, denn
/// unterschreiben kann nur ein Administrator aus dem geprüften <see cref="AdminLog"/>.
/// <list type="bullet">
/// <item>Format v2 (klassisch): nur der X25519-Schlüssel.</item>
/// <item>Format v3 (hybrid): X25519- und ML-KEM-768-Schlüssel gemeinsam. Eine v2-Bestätigung gilt nie für ein Konto mit
///   ML-KEM-Schlüssel – das Entfernen des ML-KEM-Teils macht die Bestätigung ungültig, statt still auf klassisch zu wechseln.</item>
/// </list>
/// Signiert wird im Format des Administrator-Schlüssels (<see cref="HybridSignature"/>).
/// </summary>
public static class UserKeyProof
{
    private static readonly byte[] Context = "itdesk-userkey:v2"u8.ToArray();
    private static readonly byte[] HybridContext = "itdesk-userkey:v3"u8.ToArray();

    /// <summary>Öffentliche Schlüssel von <paramref name="login"/> bestätigen (mit ML-KEM-Schlüssel im Format v3).</summary>
    public static byte[] Sign(UserPrivateKey admin, string login, ReadOnlySpan<byte> publicKey, byte[]? kemPublicKey = null) =>
        admin.Sign(Message(login, publicKey, kemPublicKey));

    /// <summary>Hat ein Administrator aus <paramref name="roster"/> genau diese Schlüssel für diesen Login bestätigt?</summary>
    public static bool Check(AdminRoster roster, string? signer, byte[]? proof, string login, ReadOnlySpan<byte> publicKey, byte[]? kemPublicKey = null)
    {
        if (signer is null || proof is null || roster.KeyOf(signer) is not { } key) return false;
        return HybridSignature.Verify(key, Message(login, publicKey, kemPublicKey), proof);
    }

    private static byte[] Message(string login, ReadOnlySpan<byte> publicKey, byte[]? kemPublicKey) => kemPublicKey is null
        ? [.. Context, .. AdminLog.Text(login.ToLowerInvariant()), .. publicKey]
        : [.. HybridContext, .. AdminLog.Text(login.ToLowerInvariant()), .. AdminLog.Text(publicKey), .. kemPublicKey];
}
