using System.Security.Cryptography;
using System.Text;
using ITDesk.Core;
using NSec.Cryptography;

namespace ITDesk.Crypto;

/// <summary>Schlüsselmaterial eines Benutzers einer Server-Datenquelle, wie es in der Datenbank liegt.</summary>
public sealed class UserKeyMaterial
{
    /// <summary>Öffentlicher X25519-Schlüssel (32 Byte, Klartext).</summary>
    public required byte[] PublicKey { get; init; }

    /// <summary>Privater X25519-Schlüssel, verschlüsselt mit Argon2id(Passwort).</summary>
    public required byte[] WrappedPrivateKey { get; init; }
    public required byte[] Salt { get; init; }
    public int MemoryKiB { get; init; }
    public int Passes { get; init; }
}

/// <summary>
/// Verschlüsselung für Team-Datenquellen (docs/TECHSTACK.md, Abschnitt Sicherheit):
/// <list type="bullet">
/// <item>Jede Datenquelle hat einen zufälligen Team-Schlüssel (Vault-Key).</item>
/// <item>Jeder Benutzer hat ein X25519-Schlüsselpaar; der private Teil ist mit seinem Passwort (Argon2id) geschützt.</item>
/// <item>Der Team-Schlüssel liegt pro Benutzer verpackt vor: ephemeres X25519 + HKDF-SHA256 + XChaCha20-Poly1305 („Sealed Box“).
///   Admins können ihn so für neue Benutzer verpacken, ohne deren Passwort zu kennen.</item>
/// </list>
/// Die Datenbank sieht nie Passwörter, private Schlüssel oder den Team-Schlüssel im Klartext.
/// </summary>
public static class TeamCrypto
{
    private static readonly KeyAgreementAlgorithm X25519 = KeyAgreementAlgorithm.X25519;
    private static readonly AeadAlgorithm Aead = AeadAlgorithm.XChaCha20Poly1305;
    private static readonly KeyDerivationAlgorithm Hkdf = KeyDerivationAlgorithm.HkdfSha256;
    private static readonly byte[] PrivateKeyAad = "itdesk:user-private-key:v1"u8.ToArray();
    private const string WrapInfo = "itdesk:team-vault-key:v1";

    /// <summary>Neues Schlüsselpaar für einen Benutzer, privater Teil mit <paramref name="password"/> geschützt.</summary>
    public static UserKeyMaterial CreateUserKeys(string password, int memoryKiB = Vault.DefaultMemoryKiB, int passes = Vault.DefaultPasses)
    {
        CheckPassword(password);
        using var key = Key.Create(X25519, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
        var priv = key.Export(KeyBlobFormat.RawPrivateKey);
        try
        {
            var (salt, sealedKey) = Vault.SealWithPassword(password, priv, PrivateKeyAad, memoryKiB, passes);
            return new UserKeyMaterial
            {
                PublicKey = key.PublicKey.Export(KeyBlobFormat.RawPublicKey),
                WrappedPrivateKey = sealedKey,
                Salt = salt,
                MemoryKiB = memoryKiB,
                Passes = passes,
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(priv);
        }
    }

    /// <summary>Privaten Schlüssel mit einem neuen Passwort schützen (Passwort ändern). Wirft bei falschem altem Passwort.</summary>
    public static UserKeyMaterial ChangePassword(UserKeyMaterial current, string oldPassword, string newPassword)
    {
        CheckPassword(newPassword);
        var priv = OpenPrivateKey(current, oldPassword);
        try
        {
            var (salt, sealedKey) = Vault.SealWithPassword(newPassword, priv, PrivateKeyAad, current.MemoryKiB, current.Passes);
            return new UserKeyMaterial { PublicKey = current.PublicKey, WrappedPrivateKey = sealedKey, Salt = salt, MemoryKiB = current.MemoryKiB, Passes = current.Passes };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(priv);
        }
    }

    /// <summary>Team-Schlüssel für einen Benutzer verpacken (nur dessen öffentlicher Schlüssel nötig).</summary>
    public static byte[] WrapVaultFor(Vault team, ReadOnlySpan<byte> recipientPublicKey, string login)
    {
        var raw = team.ExportKey();
        try { return Seal(raw, recipientPublicKey, login); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    /// <summary>Privaten Schlüssel für die Dauer der Sitzung entsperren. Wirft <see cref="WrongPasswordException"/> bei falschem Passwort.</summary>
    public static UserPrivateKey Unlock(UserKeyMaterial user, string password)
    {
        var priv = OpenPrivateKey(user, password);
        try
        {
            var key = Key.Import(X25519, priv, KeyBlobFormat.RawPrivateKey, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.None });
            return new UserPrivateKey(key, user.PublicKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(priv);
        }
    }

    /// <summary>Team-Tresor mit Passwort und eigenem Schlüsselmaterial öffnen.</summary>
    public static Vault OpenVault(UserKeyMaterial user, string password, byte[] wrappedVaultKey, string login)
    {
        using var key = Unlock(user, password);
        return key.OpenVault(wrappedVaultKey, login);
    }

    internal static byte[]? UnsealVaultKey(Key privateKey, ReadOnlySpan<byte> ownPublicKey, ReadOnlySpan<byte> blob, string login) =>
        Unseal(privateKey, ownPublicKey, blob, login);

    private static byte[] OpenPrivateKey(UserKeyMaterial user, string password) =>
        Vault.OpenWithPassword(password, user.Salt, user.WrappedPrivateKey, PrivateKeyAad, user.MemoryKiB, user.Passes)
        ?? throw new WrongPasswordException();

    // Format: ephemerer öffentlicher Schlüssel (32) || Nonce (24) || Ciphertext + Tag
    private static byte[] Seal(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> recipientPublicKey, string login)
    {
        var recipient = PublicKey.Import(X25519, recipientPublicKey, KeyBlobFormat.RawPublicKey);
        using var eph = Key.Create(X25519);
        var ephPub = eph.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        using var shared = X25519.Agree(eph, recipient) ?? throw new CryptographicException("Schlüsselvereinbarung fehlgeschlagen.");
        var info = Info(ephPub, recipientPublicKey, login);
        using var key = Hkdf.DeriveKey(shared, ReadOnlySpan<byte>.Empty, info, Aead);
        var sealedBox = Vault.SealWith(key, plaintext, info);
        return [.. ephPub, .. sealedBox];
    }

    private static byte[]? Unseal(Key privateKey, ReadOnlySpan<byte> ownPublicKey, ReadOnlySpan<byte> blob, string login)
    {
        if (blob.Length < 32 + 24 + 16) return null;
        var ephPub = blob[..32];
        if (!PublicKey.TryImport(X25519, ephPub, KeyBlobFormat.RawPublicKey, out var eph) || eph is null) return null;
        using var shared = X25519.Agree(privateKey, eph);
        if (shared is null) return null;
        var info = Info(ephPub, ownPublicKey, login);
        using var key = Hkdf.DeriveKey(shared, ReadOnlySpan<byte>.Empty, info, Aead);
        return Vault.OpenWith(key, blob[32..], info);
    }

    // Gebunden an beide öffentlichen Schlüssel und den Login: verpackte Schlüssel lassen sich nicht zwischen Benutzern vertauschen.
    private static byte[] Info(ReadOnlySpan<byte> ephPub, ReadOnlySpan<byte> recipientPub, string login) =>
        [.. Encoding.UTF8.GetBytes(WrapInfo), .. ephPub, .. recipientPub, .. Encoding.UTF8.GetBytes(login.ToLowerInvariant())];

    private static void CheckPassword(string password)
    {
        if (password.Length < Vault.MinPasswordLength)
            throw new ArgumentException($"Das Passwort muss mindestens {Vault.MinPasswordLength} Zeichen haben.");
    }
}

/// <summary>
/// Entsperrter privater Schlüssel eines Benutzers (im geschützten Speicher von libsodium, nicht exportierbar).
/// Wird für die Dauer der Verbindung gehalten, damit nach einem Schlüsselwechsel ohne erneute Passwortabfrage
/// der neue Team-Schlüssel geöffnet werden kann.
/// </summary>
public sealed class UserPrivateKey : IDisposable
{
    private readonly Key _key;

    internal UserPrivateKey(Key key, byte[] publicKey)
    {
        _key = key;
        PublicKey = publicKey;
    }

    public byte[] PublicKey { get; }

    /// <summary>Team-Tresor aus dem für diesen Benutzer verpackten Schlüssel öffnen.</summary>
    public Vault OpenVault(byte[] wrappedVaultKey, string login)
    {
        var raw = TeamCrypto.UnsealVaultKey(_key, PublicKey, wrappedVaultKey, login)
            ?? throw new InvalidDataSourceException("Der Team-Schlüssel für diesen Benutzer ist ungültig. Bitte einen Administrator, den Zugang neu zu vergeben.");
        try { return Vault.FromKey(raw, exportable: true); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public void Dispose() => _key.Dispose();
}
