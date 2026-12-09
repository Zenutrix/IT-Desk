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

    /// <summary>Öffentlicher Ed25519-Signaturschlüssel (32 Byte); <c>null</c>, solange der Benutzer noch keinen erzeugt hat.</summary>
    public byte[]? SigningPublicKey { get; init; }

    /// <summary>Privater Ed25519-Schlüssel, mit derselben Argon2id-Ableitung wie <see cref="WrappedPrivateKey"/> verpackt.</summary>
    public byte[]? WrappedSigningKey { get; init; }
}

/// <summary>
/// Verschlüsselung für Team-Datenquellen (docs/TECHSTACK.md, Abschnitt Sicherheit):
/// <list type="bullet">
/// <item>Jede Datenquelle hat einen zufälligen Team-Schlüssel (Vault-Key).</item>
/// <item>Jeder Benutzer hat ein X25519-Schlüsselpaar; der private Teil ist mit seinem Passwort (Argon2id) geschützt.</item>
/// <item>Der Team-Schlüssel liegt pro Benutzer verpackt vor: ephemeres X25519 + HKDF-SHA256 + XChaCha20-Poly1305 („Sealed Box“).
///   Admins können ihn so für neue Benutzer verpacken, ohne deren Passwort zu kennen.</item>
/// </list>
/// Die Datenbank sieht nie Passwörter, private Schlüssel oder den Team-Schlüssel im Klartext. Für das Datenbank-Login
/// bekommt sie nur einen mit Argon2id abgeleiteten Wert (<see cref="DbCredential"/>).
/// </summary>
public static class TeamCrypto
{
    private static readonly KeyAgreementAlgorithm X25519 = KeyAgreementAlgorithm.X25519;
    private static readonly AeadAlgorithm Aead = AeadAlgorithm.XChaCha20Poly1305;
    private static readonly KeyDerivationAlgorithm Hkdf = KeyDerivationAlgorithm.HkdfSha256;
    private static readonly SignatureAlgorithm Ed25519 = SignatureAlgorithm.Ed25519;
    private static readonly byte[] PrivateKeyAad = "itdesk:user-private-key:v1"u8.ToArray();
    private static readonly byte[] SigningKeyAad = "itdesk:user-signing-key:v1"u8.ToArray();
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

    /// <summary>
    /// Persönlichen Signaturschlüssel erzeugen. Das geschieht nur auf dem Rechner des Benutzers selbst (mit seinem Passwort),
    /// damit niemand sonst ihn kennt – auch nicht, wer das Konto angelegt hat. Wirft bei falschem Passwort.
    /// </summary>
    public static UserKeyMaterial AddSigningKey(UserKeyMaterial current, string password)
    {
        if (current.SigningPublicKey is not null) throw new InvalidOperationException("Der Benutzer hat schon einen Signaturschlüssel.");
        using var kek = Vault.DeriveFromPassword(password, current.Salt, current.MemoryKiB, current.Passes);
        var priv = Vault.OpenWith(kek, current.WrappedPrivateKey, PrivateKeyAad) ?? throw new WrongPasswordException();
        try { CheckPublicKey(priv, current.PublicKey); }
        finally { CryptographicOperations.ZeroMemory(priv); }

        using var key = Key.Create(Ed25519, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
        var seed = key.Export(KeyBlobFormat.RawPrivateKey);
        try
        {
            return new UserKeyMaterial
            {
                PublicKey = current.PublicKey, WrappedPrivateKey = current.WrappedPrivateKey, Salt = current.Salt,
                MemoryKiB = current.MemoryKiB, Passes = current.Passes,
                SigningPublicKey = key.PublicKey.Export(KeyBlobFormat.RawPublicKey),
                WrappedSigningKey = Vault.SealWith(kek, seed, SigningKeyAad),
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>Private Schlüssel mit einem neuen Passwort schützen (Passwort ändern). Wirft bei falschem altem Passwort.</summary>
    public static UserKeyMaterial ChangePassword(UserKeyMaterial current, string oldPassword, string newPassword)
    {
        CheckPassword(newPassword);
        var (priv, seed) = OpenPrivateParts(current, oldPassword);
        try
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            using var kek = Vault.DeriveFromPassword(newPassword, salt, current.MemoryKiB, current.Passes);
            return new UserKeyMaterial
            {
                PublicKey = current.PublicKey,
                WrappedPrivateKey = Vault.SealWith(kek, priv, PrivateKeyAad),
                Salt = salt,
                MemoryKiB = current.MemoryKiB,
                Passes = current.Passes,
                SigningPublicKey = current.SigningPublicKey,
                WrappedSigningKey = seed is null ? null : Vault.SealWith(kek, seed, SigningKeyAad),
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(priv);
            if (seed is not null) CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>Team-Schlüssel für einen Benutzer verpacken (nur dessen öffentlicher Schlüssel nötig).</summary>
    public static byte[] WrapVaultFor(Vault team, ReadOnlySpan<byte> recipientPublicKey, string login)
    {
        var raw = team.ExportKey();
        try { return Seal(raw, recipientPublicKey, login); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    /// <summary>Private Schlüssel für die Dauer der Sitzung entsperren. Wirft <see cref="WrongPasswordException"/> bei falschem Passwort.</summary>
    public static UserPrivateKey Unlock(UserKeyMaterial user, string password)
    {
        var (priv, seed) = OpenPrivateParts(user, password);
        Key? key = null, signing = null;
        try
        {
            key = Key.Import(X25519, priv, KeyBlobFormat.RawPrivateKey, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.None });
            if (seed is not null)
            {
                signing = Key.Import(Ed25519, seed, KeyBlobFormat.RawPrivateKey, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.None });
                if (!signing.PublicKey.Export(KeyBlobFormat.RawPublicKey).AsSpan().SequenceEqual(user.SigningPublicKey))
                    throw new InvalidDataSourceException("Der Signaturschlüssel passt nicht zum gespeicherten öffentlichen Schlüssel.");
            }
            return new UserPrivateKey(key, user.PublicKey, signing, user.SigningPublicKey);
        }
        catch
        {
            key?.Dispose();
            signing?.Dispose();
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(priv);
            if (seed is not null) CryptographicOperations.ZeroMemory(seed);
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

    // Öffentlichen Schlüssel aus dem privaten ableiten: Ein in der Datenbank ausgetauschter Schlüssel fällt auf, bevor
    // irgendetwas damit geschrieben oder unterschrieben wird.
    private static void CheckPublicKey(byte[] priv, byte[] expected)
    {
        using var key = Key.Import(X25519, priv, KeyBlobFormat.RawPrivateKey, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.None });
        if (!key.PublicKey.Export(KeyBlobFormat.RawPublicKey).AsSpan().SequenceEqual(expected))
            throw new InvalidDataSourceException("Dein öffentlicher Schlüssel in der Datenbank wurde verändert. Melde dich nicht weiter an und kläre das mit dem " +
                "Betreiber der Datenbank. Ein Administrator kann danach dein Passwort zurücksetzen.");
    }

    // Eine Argon2id-Ableitung für beide privaten Teile.
    private static (byte[] Private, byte[]? SigningSeed) OpenPrivateParts(UserKeyMaterial user, string password)
    {
        if ((user.SigningPublicKey is null) != (user.WrappedSigningKey is null))
            throw new InvalidDataSourceException("Der Signaturschlüssel des Benutzers ist unvollständig gespeichert.");
        using var kek = Vault.DeriveFromPassword(password, user.Salt, user.MemoryKiB, user.Passes);
        var priv = Vault.OpenWith(kek, user.WrappedPrivateKey, PrivateKeyAad) ?? throw new WrongPasswordException();
        try { CheckPublicKey(priv, user.PublicKey); }
        catch { CryptographicOperations.ZeroMemory(priv); throw; }
        if (user.WrappedSigningKey is null) return (priv, null);
        var seed = Vault.OpenWith(kek, user.WrappedSigningKey, SigningKeyAad);
        if (seed is null)
        {
            CryptographicOperations.ZeroMemory(priv);
            throw new InvalidDataSourceException("Der Signaturschlüssel des Benutzers lässt sich nicht öffnen.");
        }
        return (priv, seed);
    }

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
    private readonly Key? _signing;

    internal UserPrivateKey(Key key, byte[] publicKey, Key? signing, byte[]? signingPublicKey)
    {
        _key = key;
        _signing = signing;
        PublicKey = publicKey;
        SigningPublicKey = signingPublicKey;
    }

    public byte[] PublicKey { get; }

    /// <summary>Öffentlicher Signaturschlüssel; <c>null</c>, wenn der Benutzer noch keinen hat.</summary>
    public byte[]? SigningPublicKey { get; }

    /// <summary>Mit dem persönlichen Signaturschlüssel signieren (Ed25519).</summary>
    public byte[] Sign(ReadOnlySpan<byte> message) =>
        SignatureAlgorithm.Ed25519.Sign(_signing ?? throw new InvalidOperationException("Für dieses Konto gibt es noch keinen Signaturschlüssel."), message);

    /// <summary>Team-Tresor aus dem für diesen Benutzer verpackten Schlüssel öffnen.</summary>
    public Vault OpenVault(byte[] wrappedVaultKey, string login)
    {
        var raw = TeamCrypto.UnsealVaultKey(_key, PublicKey, wrappedVaultKey, login)
            ?? throw new InvalidDataSourceException("Der Team-Schlüssel für diesen Benutzer ist ungültig. Bitte einen Administrator, den Zugang neu zu vergeben.");
        try { return Vault.FromKey(raw, exportable: true); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public void Dispose()
    {
        _key.Dispose();
        _signing?.Dispose();
    }
}
