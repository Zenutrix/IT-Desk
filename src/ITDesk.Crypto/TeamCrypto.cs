using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using ITDesk.Core;
using NSec.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;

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

    /// <summary>
    /// Öffentlicher Signaturschlüssel: klassisch Ed25519 (32 Byte) oder hybrid Ed25519 + ML-DSA-65 (<see cref="HybridSignature"/>);
    /// <c>null</c>, solange der Benutzer noch keinen erzeugt hat.
    /// </summary>
    public byte[]? SigningPublicKey { get; init; }

    /// <summary>Privater Signaturschlüssel (Seed bzw. beide Seeds), mit derselben Argon2id-Ableitung wie <see cref="WrappedPrivateKey"/> verpackt.</summary>
    public byte[]? WrappedSigningKey { get; init; }

    /// <summary>Öffentlicher ML-KEM-768-Schlüssel (1184 Byte); <c>null</c> bei Konten aus der Zeit vor den quantensicheren Verfahren.</summary>
    public byte[]? KemPublicKey { get; init; }

    /// <summary>ML-KEM-Seed, mit derselben Argon2id-Ableitung verpackt.</summary>
    public byte[]? WrappedKemKey { get; init; }

    /// <summary>Hat der Benutzer einen ML-KEM-Schlüssel (Team-Schlüssel kann hybrid verpackt werden)?</summary>
    public bool HasKem => KemPublicKey is not null;

    /// <summary>Hat der Benutzer einen hybriden Signaturschlüssel?</summary>
    public bool HasHybridSigning => SigningPublicKey is not null && HybridSignature.IsHybridKey(SigningPublicKey);

    /// <summary>Vollständig auf den quantensicheren Verfahren (ML-KEM und hybrider Signaturschlüssel).</summary>
    public bool IsPostQuantum => HasKem && HasHybridSigning;
}

/// <summary>
/// Verschlüsselung für Team-Datenquellen (docs/TECHSTACK.md, Abschnitt Sicherheit):
/// <list type="bullet">
/// <item>Jede Datenquelle hat einen zufälligen Team-Schlüssel (Vault-Key).</item>
/// <item>Jeder Benutzer hat ein X25519- und ein ML-KEM-768-Schlüsselpaar; die privaten Teile sind mit seinem Passwort (Argon2id) geschützt.</item>
/// <item>Der Team-Schlüssel liegt pro Benutzer verpackt vor. Hybrid (Format 2): ephemeres X25519 und ML-KEM-768, beide
///   Geheimnisse samt Chiffretexten und öffentlichen Schlüsseln über HKDF-SHA256 kombiniert (ähnlich X-Wing), dann
///   XChaCha20-Poly1305. Sicher, solange eines der beiden Verfahren hält. Klassisch (Format 1, Bestand): nur X25519.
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
    private static readonly byte[] HybridSigningKeyAad = "itdesk:user-signing-key:v2"u8.ToArray();
    private static readonly byte[] KemKeyAad = "itdesk:user-kem-key:v1"u8.ToArray();
    private const string WrapInfo = "itdesk:team-vault-key:v1";
    private const string HybridWrapInfo = "itdesk:team-vault-key:v2";
    private const string AttestInfo = "itdesk:kem-attest:v1";

    /// <summary>Formatkennung hybrid verpackter Team-Schlüssel.</summary>
    public const byte HybridWrapVersion = 2;

    // Klassisch: ephemerer öffentlicher Schlüssel (32) ‖ Nonce (24) ‖ Ciphertext (32) ‖ Tag (16)
    private const int ClassicWrapSize = 32 + 24 + 32 + 16;
    // Hybrid: 0x02 ‖ ephemerer X25519 (32) ‖ ML-KEM-Chiffretext (1088) ‖ Nonce (24) ‖ Ciphertext (32) ‖ Tag (16)
    private const int HybridWrapSize = 1 + 32 + MlKem.CiphertextSize + 24 + 32 + 16;

    private static KeyCreationParameters Exportable => new() { ExportPolicy = KeyExportPolicies.AllowPlaintextExport };
    private static KeyCreationParameters NoExport => new() { ExportPolicy = KeyExportPolicies.None };

    /// <summary>Neue Schlüsselpaare (X25519 und ML-KEM-768) für einen Benutzer, private Teile mit <paramref name="password"/> geschützt.</summary>
    public static UserKeyMaterial CreateUserKeys(string password, int memoryKiB = Vault.DefaultMemoryKiB, int passes = Vault.DefaultPasses)
    {
        CheckPassword(password);
        using var key = Key.Create(X25519, Exportable);
        var priv = key.Export(KeyBlobFormat.RawPrivateKey);
        var (kemPub, kemSeed) = MlKem.Generate();
        try
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            using var kek = Vault.DeriveFromPassword(password, salt, memoryKiB, passes);
            return new UserKeyMaterial
            {
                PublicKey = key.PublicKey.Export(KeyBlobFormat.RawPublicKey),
                WrappedPrivateKey = Vault.SealWith(kek, priv, PrivateKeyAad),
                Salt = salt,
                MemoryKiB = memoryKiB,
                Passes = passes,
                KemPublicKey = kemPub,
                WrappedKemKey = Vault.SealWith(kek, kemSeed, KemKeyAad),
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(priv);
            CryptographicOperations.ZeroMemory(kemSeed);
        }
    }

    /// <summary>
    /// Persönlichen (hybriden) Signaturschlüssel erzeugen. Das geschieht nur auf dem Rechner des Benutzers selbst (mit seinem
    /// Passwort), damit niemand sonst ihn kennt – auch nicht, wer das Konto angelegt hat. Wirft bei falschem Passwort.
    /// </summary>
    public static UserKeyMaterial AddSigningKey(UserKeyMaterial current, string password)
    {
        if (current.SigningPublicKey is not null) throw new InvalidOperationException("Der Benutzer hat schon einen Signaturschlüssel.");
        return UpgradeKeys(current, password);
    }

    /// <summary>Fehlen dem Konto quantensichere Schlüssel (ML-KEM oder hybrider Signaturschlüssel)?</summary>
    public static bool NeedsUpgrade(UserKeyMaterial material) => !material.IsPostQuantum;

    /// <summary>
    /// Ergänzt fehlende Schlüssel mit dem Passwort des Benutzers: ML-KEM-768, falls nicht vorhanden, und einen hybriden
    /// Signaturschlüssel. Ein vorhandener Ed25519-Schlüssel bleibt der Ed25519-Teil (so kann ein Administrator den Wechsel mit
    /// seinem bisherigen Schlüssel im Log bestätigen). Der X25519-Schlüssel bleibt unverändert. Wirft bei falschem Passwort.
    /// </summary>
    public static UserKeyMaterial UpgradeKeys(UserKeyMaterial current, string password)
    {
        using var kek = Vault.DeriveFromPassword(password, current.Salt, current.MemoryKiB, current.Passes);
        var parts = OpenParts(current, kek);
        byte[]? kemSeed = null, edSeed = null, dsaSeed = null;
        try
        {
            byte[] kemPub;
            byte[] wrappedKem;
            if (current.KemPublicKey is null)
            {
                (kemPub, kemSeed) = MlKem.Generate();
                wrappedKem = Vault.SealWith(kek, kemSeed, KemKeyAad);
            }
            else
            {
                kemPub = current.KemPublicKey;
                wrappedKem = current.WrappedKemKey!;
            }

            byte[] signingPub, wrappedSigning;
            if (current.HasHybridSigning)
            {
                signingPub = current.SigningPublicKey!;
                wrappedSigning = current.WrappedSigningKey!;
            }
            else
            {
                if (parts.EdSeed is not null) edSeed = parts.EdSeed.ToArray();
                else
                {
                    using var ed = Key.Create(Ed25519, Exportable);
                    edSeed = ed.Export(KeyBlobFormat.RawPrivateKey);
                }
                (var dsaPub, dsaSeed) = MlDsa.Generate();
                using var edKey = Key.Import(Ed25519, edSeed, KeyBlobFormat.RawPrivateKey, NoExport);
                signingPub = [HybridSignature.Version, .. edKey.PublicKey.Export(KeyBlobFormat.RawPublicKey), .. dsaPub];
                wrappedSigning = Vault.SealWith(kek, [.. edSeed, .. dsaSeed], HybridSigningKeyAad);
            }

            return new UserKeyMaterial
            {
                PublicKey = current.PublicKey, WrappedPrivateKey = current.WrappedPrivateKey, Salt = current.Salt,
                MemoryKiB = current.MemoryKiB, Passes = current.Passes,
                SigningPublicKey = signingPub, WrappedSigningKey = wrappedSigning,
                KemPublicKey = kemPub, WrappedKemKey = wrappedKem,
            };
        }
        finally
        {
            parts.Clear();
            if (kemSeed is not null) CryptographicOperations.ZeroMemory(kemSeed);
            if (edSeed is not null) CryptographicOperations.ZeroMemory(edSeed);
            if (dsaSeed is not null) CryptographicOperations.ZeroMemory(dsaSeed);
        }
    }

    /// <summary>Nur für Tests: Schlüssel wie vor den quantensicheren Verfahren (nur X25519, ohne ML-KEM).</summary>
    internal static UserKeyMaterial CreateLegacyUserKeys(string password, int memoryKiB = Vault.DefaultMemoryKiB, int passes = Vault.DefaultPasses)
    {
        var m = CreateUserKeys(password, memoryKiB, passes);
        return new UserKeyMaterial { PublicKey = m.PublicKey, WrappedPrivateKey = m.WrappedPrivateKey, Salt = m.Salt, MemoryKiB = m.MemoryKiB, Passes = m.Passes };
    }

    /// <summary>Nur für Tests: klassischer Ed25519-Signaturschlüssel wie vor den quantensicheren Verfahren.</summary>
    internal static UserKeyMaterial AddClassicSigningKey(UserKeyMaterial current, string password)
    {
        if (current.SigningPublicKey is not null) throw new InvalidOperationException("Der Benutzer hat schon einen Signaturschlüssel.");
        using var kek = Vault.DeriveFromPassword(password, current.Salt, current.MemoryKiB, current.Passes);
        OpenParts(current, kek).Clear();
        using var key = Key.Create(Ed25519, Exportable);
        var seed = key.Export(KeyBlobFormat.RawPrivateKey);
        try
        {
            return new UserKeyMaterial
            {
                PublicKey = current.PublicKey, WrappedPrivateKey = current.WrappedPrivateKey, Salt = current.Salt,
                MemoryKiB = current.MemoryKiB, Passes = current.Passes,
                SigningPublicKey = key.PublicKey.Export(KeyBlobFormat.RawPublicKey),
                WrappedSigningKey = Vault.SealWith(kek, seed, SigningKeyAad),
                KemPublicKey = current.KemPublicKey, WrappedKemKey = current.WrappedKemKey,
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
        OpenedParts parts;
        using (var oldKek = Vault.DeriveFromPassword(oldPassword, current.Salt, current.MemoryKiB, current.Passes))
            parts = OpenParts(current, oldKek);
        try
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            using var kek = Vault.DeriveFromPassword(newPassword, salt, current.MemoryKiB, current.Passes);
            return new UserKeyMaterial
            {
                PublicKey = current.PublicKey,
                WrappedPrivateKey = Vault.SealWith(kek, parts.X25519, PrivateKeyAad),
                Salt = salt,
                MemoryKiB = current.MemoryKiB,
                Passes = current.Passes,
                SigningPublicKey = current.SigningPublicKey,
                WrappedSigningKey = parts.EdSeed is null ? null
                    : parts.DsaSeed is null ? Vault.SealWith(kek, parts.EdSeed, SigningKeyAad)
                    : Vault.SealWith(kek, [.. parts.EdSeed, .. parts.DsaSeed], HybridSigningKeyAad),
                KemPublicKey = current.KemPublicKey,
                WrappedKemKey = parts.KemSeed is null ? null : Vault.SealWith(kek, parts.KemSeed, KemKeyAad),
            };
        }
        finally
        {
            parts.Clear();
        }
    }

    /// <summary>Team-Schlüssel für einen Benutzer verpacken: hybrid, wenn er einen ML-KEM-Schlüssel hat, sonst klassisch.</summary>
    public static byte[] WrapVaultFor(Vault team, UserKeyMaterial recipient, string login) =>
        WrapVaultFor(team, recipient.PublicKey, recipient.KemPublicKey, login);

    /// <summary>
    /// Team-Schlüssel für einen Benutzer verpacken (nur dessen öffentliche Schlüssel nötig). Mit <paramref name="kemPublicKey"/>
    /// hybrid (X25519 + ML-KEM-768), ohne klassisch (nur X25519, für Konten aus der Zeit davor).
    /// </summary>
    public static byte[] WrapVaultFor(Vault team, ReadOnlySpan<byte> recipientPublicKey, byte[]? kemPublicKey, string login)
    {
        var raw = team.ExportKey();
        try { return kemPublicKey is null ? Seal(raw, recipientPublicKey, login) : SealHybrid(raw, recipientPublicKey, kemPublicKey, login); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    /// <summary>Ist der verpackte Team-Schlüssel im hybriden Format?</summary>
    public static bool IsHybridWrap(ReadOnlySpan<byte> wrapped) => wrapped.Length == HybridWrapSize && wrapped[0] == HybridWrapVersion;

    /// <summary>
    /// Bestätigung des eigenen ML-KEM-Schlüssels gegenüber Administratoren: HMAC mit einem aus dem Team-Schlüssel der
    /// Generation abgeleiteten Schlüssel über Login und beide öffentlichen Schlüssel. Der Datenbankbetreiber kennt den
    /// Team-Schlüssel nicht und kann so keinen ML-KEM-Schlüssel unterschieben, den ein Administrator dann bestätigt.
    /// </summary>
    public static byte[] AttestKem(Vault team, int generation, string login, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> kemPublicKey)
    {
        var raw = team.ExportKey();
        byte[]? macKey = null;
        try
        {
            macKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, raw, 32, [], Encoding.UTF8.GetBytes(AttestInfo));
            Span<byte> g = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(g, generation);
            byte[] message = [.. g, .. AdminLog.Text(login.ToLowerInvariant()), .. publicKey, .. kemPublicKey];
            return HMACSHA256.HashData(macKey, message);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
            if (macKey is not null) CryptographicOperations.ZeroMemory(macKey);
        }
    }

    /// <summary>Prüft eine Bestätigung aus <see cref="AttestKem"/>.</summary>
    public static bool CheckKemAttestation(Vault team, int generation, string login, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> kemPublicKey,
        ReadOnlySpan<byte> attestation) =>
        attestation.Length == 32 && CryptographicOperations.FixedTimeEquals(AttestKem(team, generation, login, publicKey, kemPublicKey), attestation);

    /// <summary>Private Schlüssel für die Dauer der Sitzung entsperren. Wirft <see cref="WrongPasswordException"/> bei falschem Passwort.</summary>
    public static UserPrivateKey Unlock(UserKeyMaterial user, string password)
    {
        OpenedParts parts;
        using (var kek = Vault.DeriveFromPassword(password, user.Salt, user.MemoryKiB, user.Passes))
            parts = OpenParts(user, kek);
        Key? key = null, signing = null;
        try
        {
            key = Key.Import(X25519, parts.X25519, KeyBlobFormat.RawPrivateKey, NoExport);
            if (parts.EdSeed is not null)
                signing = Key.Import(Ed25519, parts.EdSeed, KeyBlobFormat.RawPrivateKey, NoExport);
            var dsa = parts.DsaSeed is null ? null : MlDsa.FromSeed(parts.DsaSeed);
            var kem = parts.KemSeed is null ? null : MlKem.FromSeed(parts.KemSeed);
            return new UserPrivateKey(key, user.PublicKey, signing, dsa, user.SigningPublicKey, kem, user.KemPublicKey);
        }
        catch
        {
            key?.Dispose();
            signing?.Dispose();
            throw;
        }
        finally
        {
            parts.Clear();
        }
    }

    /// <summary>Team-Tresor mit Passwort und eigenem Schlüsselmaterial öffnen.</summary>
    public static Vault OpenVault(UserKeyMaterial user, string password, byte[] wrappedVaultKey, string login)
    {
        using var key = Unlock(user, password);
        return key.OpenVault(wrappedVaultKey, login);
    }

    internal static byte[]? UnsealVaultKey(Key privateKey, ReadOnlySpan<byte> ownPublicKey, MLKemPrivateKeyParameters? kem, byte[]? ownKemPublicKey,
        ReadOnlySpan<byte> blob, string login)
    {
        if (IsHybridWrap(blob))
            return kem is null || ownKemPublicKey is null ? null : UnsealHybrid(privateKey, ownPublicKey, kem, ownKemPublicKey, blob, login);
        return blob.Length == ClassicWrapSize ? Unseal(privateKey, ownPublicKey, blob, login) : null;
    }

    private static InvalidDataSourceException KeyReplaced() => new(
        "Dein öffentlicher Schlüssel in der Datenbank wurde verändert. Melde dich nicht weiter an und kläre das mit dem " +
        "Betreiber der Datenbank. Ein Administrator kann danach dein Passwort zurücksetzen.");

    /// <summary>Geöffnete private Teile (Klartext, nach Gebrauch mit <see cref="Clear"/> löschen).</summary>
    private sealed record OpenedParts(byte[] X25519, byte[]? EdSeed, byte[]? DsaSeed, byte[]? KemSeed)
    {
        public void Clear()
        {
            CryptographicOperations.ZeroMemory(X25519);
            if (EdSeed is not null) CryptographicOperations.ZeroMemory(EdSeed);
            if (DsaSeed is not null) CryptographicOperations.ZeroMemory(DsaSeed);
            if (KemSeed is not null) CryptographicOperations.ZeroMemory(KemSeed);
        }
    }

    // Eine Argon2id-Ableitung für alle privaten Teile. Zu jedem Teil wird der öffentliche Schlüssel neu abgeleitet und
    // verglichen: Ein in der Datenbank ausgetauschter Schlüssel fällt auf, bevor irgendetwas damit geschrieben oder
    // unterschrieben wird.
    private static OpenedParts OpenParts(UserKeyMaterial user, Key kek)
    {
        if ((user.SigningPublicKey is null) != (user.WrappedSigningKey is null))
            throw new InvalidDataSourceException("Der Signaturschlüssel des Benutzers ist unvollständig gespeichert.");
        if ((user.KemPublicKey is null) != (user.WrappedKemKey is null))
            throw new InvalidDataSourceException("Der ML-KEM-Schlüssel des Benutzers ist unvollständig gespeichert.");
        if (user.SigningPublicKey is not null && !HybridSignature.IsValidKey(user.SigningPublicKey))
            throw new InvalidDataSourceException("Der Signaturschlüssel des Benutzers hat ein unbekanntes Format.");

        var priv = Vault.OpenWith(kek, user.WrappedPrivateKey, PrivateKeyAad) ?? throw new WrongPasswordException();
        byte[]? ed = null, dsa = null, kem = null;
        try
        {
            using (var x = Key.Import(X25519, priv, KeyBlobFormat.RawPrivateKey, NoExport))
                if (!x.PublicKey.Export(KeyBlobFormat.RawPublicKey).AsSpan().SequenceEqual(user.PublicKey)) throw KeyReplaced();

            if (user.WrappedSigningKey is not null)
            {
                var hybrid = user.HasHybridSigning;
                var seed = Vault.OpenWith(kek, user.WrappedSigningKey, hybrid ? HybridSigningKeyAad : SigningKeyAad)
                    ?? throw new InvalidDataSourceException("Der Signaturschlüssel des Benutzers lässt sich nicht öffnen.");
                if (seed.Length != (hybrid ? 32 + MlDsa.SeedSize : 32))
                {
                    CryptographicOperations.ZeroMemory(seed);
                    throw new InvalidDataSourceException("Der Signaturschlüssel des Benutzers lässt sich nicht öffnen.");
                }
                ed = seed[..32];
                if (hybrid) dsa = seed[32..];
                CryptographicOperations.ZeroMemory(seed);
                using var edKey = Key.Import(Ed25519, ed, KeyBlobFormat.RawPrivateKey, NoExport);
                var expectedEd = HybridSignature.Ed25519Part(user.SigningPublicKey);
                var ok = edKey.PublicKey.Export(KeyBlobFormat.RawPublicKey).AsSpan().SequenceEqual(expectedEd);
                if (hybrid) ok &= MlDsa.PublicKeyOf(MlDsa.FromSeed(dsa!)).AsSpan().SequenceEqual(user.SigningPublicKey.AsSpan(33));
                if (!ok) throw new InvalidDataSourceException("Der Signaturschlüssel passt nicht zum gespeicherten öffentlichen Schlüssel.");
            }

            if (user.WrappedKemKey is not null)
            {
                kem = Vault.OpenWith(kek, user.WrappedKemKey, KemKeyAad)
                    ?? throw new InvalidDataSourceException("Der ML-KEM-Schlüssel des Benutzers lässt sich nicht öffnen.");
                if (kem.Length != MlKem.SeedSize || !MlKem.PublicKeyOf(MlKem.FromSeed(kem)).AsSpan().SequenceEqual(user.KemPublicKey))
                    throw KeyReplaced();
            }
            return new OpenedParts(priv, ed, dsa, kem);
        }
        catch
        {
            new OpenedParts(priv, ed, dsa, kem).Clear();
            throw;
        }
    }

    // Format 1: ephemerer öffentlicher Schlüssel (32) || Nonce (24) || Ciphertext + Tag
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

    // Format 2: 0x02 || ephemerer X25519 (32) || ML-KEM-Chiffretext (1088) || Nonce (24) || Ciphertext + Tag
    private static byte[] SealHybrid(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> recipientPublicKey, byte[] kemPublicKey, string login)
    {
        var recipient = PublicKey.Import(X25519, recipientPublicKey, KeyBlobFormat.RawPublicKey);
        var (kemCiphertext, kemSecret) = MlKem.Encapsulate(kemPublicKey) ?? throw new CryptographicException("Ungültiger ML-KEM-Schlüssel.");
        using var eph = Key.Create(X25519);
        var ephPub = eph.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        using var shared = X25519.Agree(eph, recipient, new SharedSecretCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport })
            ?? throw new CryptographicException("Schlüsselvereinbarung fehlgeschlagen.");
        var info = HybridInfo(ephPub, recipientPublicKey, kemCiphertext, kemPublicKey, login);
        using var key = CombineHybrid(kemSecret, shared, info);
        var sealedBox = Vault.SealWith(key, plaintext, info);
        return [HybridWrapVersion, .. ephPub, .. kemCiphertext, .. sealedBox];
    }

    private static byte[]? UnsealHybrid(Key privateKey, ReadOnlySpan<byte> ownPublicKey, MLKemPrivateKeyParameters kem, byte[] ownKemPublicKey,
        ReadOnlySpan<byte> blob, string login)
    {
        var ephPub = blob.Slice(1, 32);
        var kemCiphertext = blob.Slice(33, MlKem.CiphertextSize);
        if (!PublicKey.TryImport(X25519, ephPub, KeyBlobFormat.RawPublicKey, out var eph) || eph is null) return null;
        using var shared = X25519.Agree(privateKey, eph, new SharedSecretCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
        if (shared is null) return null;
        var kemSecret = MlKem.Decapsulate(kem, kemCiphertext);
        var info = HybridInfo(ephPub, ownPublicKey, kemCiphertext, ownKemPublicKey, login);
        using var key = CombineHybrid(kemSecret, shared, info);
        return Vault.OpenWith(key, blob[(33 + MlKem.CiphertextSize)..], info);
    }

    // Kombinierer: HKDF-SHA256(ikm = ss_MLKEM ‖ ss_X25519, info = Kennung ‖ X25519-Chiffretext ‖ X25519-Empfänger ‖
    // SHA-256(ML-KEM-Chiffretext) ‖ SHA-256(ML-KEM-Empfänger) ‖ Login). Wie bei X-Wing bindet das den Schlüssel an beide
    // Verfahren; zusätzlich (über X-Wing hinaus) an ML-KEM-Chiffretext und -Schlüssel sowie den Login.
    private static Key CombineHybrid(byte[] kemSecret, SharedSecret x25519, byte[] info)
    {
        var xSecret = x25519.Export(SharedSecretBlobFormat.RawSharedSecret);
        byte[] ikm = [.. kemSecret, .. xSecret];
        var raw = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, Aead.KeySize, [], info);
        try { return Key.Import(Aead, raw, KeyBlobFormat.RawSymmetricKey, NoExport); }
        finally
        {
            CryptographicOperations.ZeroMemory(kemSecret);
            CryptographicOperations.ZeroMemory(xSecret);
            CryptographicOperations.ZeroMemory(ikm);
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    // Gebunden an beide öffentlichen Schlüssel und den Login: verpackte Schlüssel lassen sich nicht zwischen Benutzern vertauschen.
    private static byte[] Info(ReadOnlySpan<byte> ephPub, ReadOnlySpan<byte> recipientPub, string login) =>
        [.. Encoding.UTF8.GetBytes(WrapInfo), .. ephPub, .. recipientPub, .. Encoding.UTF8.GetBytes(login.ToLowerInvariant())];

    private static byte[] HybridInfo(ReadOnlySpan<byte> ephPub, ReadOnlySpan<byte> recipientPub, ReadOnlySpan<byte> kemCiphertext,
        ReadOnlySpan<byte> kemPublicKey, string login) =>
        [.. Encoding.UTF8.GetBytes(HybridWrapInfo), .. ephPub, .. recipientPub, .. SHA256.HashData(kemCiphertext), .. SHA256.HashData(kemPublicKey),
            .. Encoding.UTF8.GetBytes(login.ToLowerInvariant())];

    private static void CheckPassword(string password)
    {
        if (password.Length < Vault.MinPasswordLength)
            throw new ArgumentException($"Das Passwort muss mindestens {Vault.MinPasswordLength} Zeichen haben.");
    }
}

/// <summary>
/// Entsperrter privater Schlüssel eines Benutzers. X25519 und Ed25519 liegen im geschützten Speicher von libsodium (nicht
/// exportierbar), ML-KEM und ML-DSA im verwalteten Speicher von BouncyCastle. Wird für die Dauer der Verbindung gehalten, damit
/// nach einem Schlüsselwechsel ohne erneute Passwortabfrage der neue Team-Schlüssel geöffnet werden kann.
/// </summary>
public sealed class UserPrivateKey : IDisposable
{
    private readonly Key _key;
    private readonly Key? _signing;
    private readonly MLDsaPrivateKeyParameters? _dsa;
    private readonly MLKemPrivateKeyParameters? _kem;

    internal UserPrivateKey(Key key, byte[] publicKey, Key? signing, MLDsaPrivateKeyParameters? dsa, byte[]? signingPublicKey,
        MLKemPrivateKeyParameters? kem, byte[]? kemPublicKey)
    {
        _key = key;
        _signing = signing;
        _dsa = dsa;
        _kem = kem;
        PublicKey = publicKey;
        SigningPublicKey = signingPublicKey;
        KemPublicKey = kemPublicKey;
    }

    public byte[] PublicKey { get; }

    /// <summary>Öffentlicher Signaturschlüssel (klassisch oder hybrid); <c>null</c>, wenn der Benutzer noch keinen hat.</summary>
    public byte[]? SigningPublicKey { get; }

    /// <summary>Öffentlicher ML-KEM-Schlüssel; <c>null</c> bei Konten ohne.</summary>
    public byte[]? KemPublicKey { get; }

    /// <summary>Mit dem persönlichen Signaturschlüssel signieren: hybrid (Ed25519 + ML-DSA-65), wenn vorhanden, sonst Ed25519.</summary>
    public byte[] Sign(ReadOnlySpan<byte> message)
    {
        var signing = _signing ?? throw new InvalidOperationException("Für dieses Konto gibt es noch keinen Signaturschlüssel.");
        if (_dsa is null) return SignatureAlgorithm.Ed25519.Sign(signing, message);
        var labeled = HybridSignature.Labeled(SigningPublicKey, message);
        return [HybridSignature.Version, .. SignatureAlgorithm.Ed25519.Sign(signing, labeled), .. MlDsa.Sign(_dsa, labeled)];
    }

    /// <summary>
    /// Nur mit dem Ed25519-Teil über die unveränderte Nachricht signieren – ausschließlich für den Log-Eintrag, mit dem ein
    /// Administrator den Wechsel von seinem bisherigen (klassischen) auf den hybriden Schlüssel bestätigt.
    /// </summary>
    internal byte[] SignClassic(ReadOnlySpan<byte> message) =>
        SignatureAlgorithm.Ed25519.Sign(_signing ?? throw new InvalidOperationException("Für dieses Konto gibt es noch keinen Signaturschlüssel."), message);

    /// <summary>Team-Tresor aus dem für diesen Benutzer verpackten Schlüssel öffnen (hybrides oder klassisches Format).</summary>
    public Vault OpenVault(byte[] wrappedVaultKey, string login)
    {
        var raw = TeamCrypto.UnsealVaultKey(_key, PublicKey, _kem, KemPublicKey, wrappedVaultKey, login)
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
