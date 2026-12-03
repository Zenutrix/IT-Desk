using System.Security.Cryptography;
using System.Text;
using ITDesk.Core;
using NSec.Cryptography;

namespace ITDesk.Crypto;

/// <summary>Parameter zum Ableiten des Schlüssels aus dem Master-Passwort und der verpackte Vault-Key.</summary>
public sealed class VaultHeader
{
    public const string KdfArgon2id = "argon2id";

    public string Kdf { get; init; } = KdfArgon2id;
    public required byte[] Salt { get; init; }
    /// <summary>Speicherbedarf in KiB.</summary>
    public int MemoryKiB { get; init; }
    public int Passes { get; init; }
    /// <summary>Nonce + Ciphertext des Vault-Keys, verschlüsselt mit dem aus dem Passwort abgeleiteten Schlüssel.</summary>
    public required byte[] WrappedKey { get; init; }
}

/// <summary>
/// Entsperrter Tresor. Hält den Vault-Key im geschützten Speicher von libsodium
/// und ver-/entschlüsselt Datensätze mit XChaCha20-Poly1305.
/// Jeder Datensatz wird an seinen Zweck gebunden (Associated Data, z. B. "entry:{id}"),
/// damit Ciphertexte nicht zwischen Datensätzen vertauscht werden können.
/// </summary>
public sealed class Vault : IDisposable
{
    /// <summary>Argon2id-Standard: 64 MiB, 3 Durchläufe (libsodium unterstützt nur Parallelität 1).</summary>
    public const int DefaultMemoryKiB = 64 * 1024;
    public const int DefaultPasses = 3;
    public const int MinPasswordLength = 8;

    private static readonly AeadAlgorithm Aead = AeadAlgorithm.XChaCha20Poly1305;
    private static readonly byte[] WrapAad = "itdesk:vault-key:v1"u8.ToArray();
    private static KeyCreationParameters NoExport => new() { ExportPolicy = KeyExportPolicies.None };

    private readonly Key _key;

    private Vault(Key key) => _key = key;

    /// <summary>Erstellt einen neuen Tresor mit zufälligem Vault-Key.</summary>
    public static (Vault Vault, VaultHeader Header) Create(string password, int memoryKiB = DefaultMemoryKiB, int passes = DefaultPasses)
    {
        if (password.Length < MinPasswordLength)
            throw new ArgumentException($"Das Master-Passwort muss mindestens {MinPasswordLength} Zeichen haben.", nameof(password));

        var salt = RandomNumberGenerator.GetBytes(16);
        var vaultKeyBytes = RandomNumberGenerator.GetBytes(Aead.KeySize);
        try
        {
            using var kek = DeriveKek(password, salt, memoryKiB, passes);
            var header = new VaultHeader
            {
                Salt = salt,
                MemoryKiB = memoryKiB,
                Passes = passes,
                WrappedKey = Seal(kek, vaultKeyBytes, WrapAad),
            };
            var key = Key.Import(Aead, vaultKeyBytes, KeyBlobFormat.RawSymmetricKey, NoExport);
            return (new Vault(key), header);
        }
        finally
        {
            Array.Clear(vaultKeyBytes);
        }
    }

    /// <summary>Entsperrt einen Tresor. Wirft <see cref="WrongPasswordException"/>, wenn das Passwort nicht passt.</summary>
    public static Vault Unlock(string password, VaultHeader header)
    {
        if (header.Kdf != VaultHeader.KdfArgon2id)
            throw new InvalidDataSourceException($"Unbekanntes Schlüsselverfahren '{header.Kdf}'.");
        if (header.MemoryKiB is < 8 * 1024 or > 4 * 1024 * 1024 || header.Passes is < 1 or > 100)
            throw new InvalidDataSourceException("Ungültige Schlüsselparameter in der Datei.");

        using var kek = DeriveKek(password, header.Salt, header.MemoryKiB, header.Passes);
        var vaultKeyBytes = Open(kek, header.WrappedKey, WrapAad) ?? throw new WrongPasswordException();
        try
        {
            return new Vault(Key.Import(Aead, vaultKeyBytes, KeyBlobFormat.RawSymmetricKey, NoExport));
        }
        finally
        {
            Array.Clear(vaultKeyBytes);
        }
    }

    /// <summary>Verschlüsselt Daten; Ergebnis = Nonce (24 Byte) || Ciphertext+Tag.</summary>
    public byte[] Encrypt(ReadOnlySpan<byte> plaintext, string purpose) =>
        Seal(_key, plaintext, Encoding.UTF8.GetBytes(purpose));

    public byte[] EncryptString(string plaintext, string purpose)
    {
        var bytes = Encoding.UTF8.GetBytes(plaintext);
        try { return Encrypt(bytes, purpose); }
        finally { Array.Clear(bytes); }
    }

    /// <summary>Entschlüsselt Daten. Wirft, wenn sie verändert wurden oder zu einem anderen Zweck gehören.</summary>
    public byte[] Decrypt(ReadOnlySpan<byte> blob, string purpose) =>
        Open(_key, blob, Encoding.UTF8.GetBytes(purpose))
        ?? throw new InvalidDataSourceException("Ein Datensatz konnte nicht entschlüsselt werden (beschädigt oder manipuliert).");

    public string DecryptString(ReadOnlySpan<byte> blob, string purpose)
    {
        var bytes = Decrypt(blob, purpose);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { Array.Clear(bytes); }
    }

    public void Dispose() => _key.Dispose();

    private static Key DeriveKek(string password, byte[] salt, int memoryKiB, int passes)
    {
        var kdf = PasswordBasedKeyDerivationAlgorithm.Argon2id(new Argon2Parameters
        {
            DegreeOfParallelism = 1,
            MemorySize = memoryKiB,
            NumberOfPasses = passes,
        });
        return kdf.DeriveKey(password, salt, Aead, NoExport);
    }

    private static byte[] Seal(Key key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        var result = new byte[Aead.NonceSize + plaintext.Length + Aead.TagSize];
        var nonce = result.AsSpan(0, Aead.NonceSize);
        RandomNumberGenerator.Fill(nonce);
        Aead.Encrypt(key, nonce, aad, plaintext, result.AsSpan(Aead.NonceSize));
        return result;
    }

    private static byte[]? Open(Key key, ReadOnlySpan<byte> blob, ReadOnlySpan<byte> aad)
    {
        if (blob.Length < Aead.NonceSize + Aead.TagSize) return null;
        var plaintext = new byte[blob.Length - Aead.NonceSize - Aead.TagSize];
        return Aead.Decrypt(key, blob[..Aead.NonceSize], aad, blob[Aead.NonceSize..], plaintext) ? plaintext : null;
    }
}
