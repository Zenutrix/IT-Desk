using ITDesk.Core;
using ITDesk.Crypto;

namespace ITDesk.Core.Tests;

public class VaultTests
{
    // Für Tests reduzierte Argon2-Kosten, damit die Suite schnell bleibt.
    private const int TestMem = 8 * 1024;

    [Fact]
    public void Roundtrip_with_correct_password()
    {
        var (vault, header) = Vault.Create("richtig-langes-pw", TestMem, 1);
        var blob = vault.EncryptString("geheim", "secret:1");
        vault.Dispose();

        using var reopened = Vault.Unlock("richtig-langes-pw", header);
        Assert.Equal("geheim", reopened.DecryptString(blob, "secret:1"));
    }

    [Fact]
    public void Wrong_password_is_rejected()
    {
        var (vault, header) = Vault.Create("richtig-langes-pw", TestMem, 1);
        vault.Dispose();
        Assert.Throws<WrongPasswordException>(() => Vault.Unlock("falsches-passwort", header));
    }

    [Fact]
    public void Ciphertext_is_bound_to_its_purpose()
    {
        var (vault, _) = Vault.Create("richtig-langes-pw", TestMem, 1);
        using (vault)
        {
            var blob = vault.EncryptString("geheim", "secret:A");
            Assert.Throws<InvalidDataSourceException>(() => vault.DecryptString(blob, "secret:B"));
        }
    }

    [Fact]
    public void Tampered_ciphertext_is_rejected()
    {
        var (vault, _) = Vault.Create("richtig-langes-pw", TestMem, 1);
        using (vault)
        {
            var blob = vault.EncryptString("geheim", "x");
            blob[^1] ^= 0x01;
            Assert.Throws<InvalidDataSourceException>(() => vault.DecryptString(blob, "x"));
        }
    }

    [Fact]
    public void Short_password_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => Vault.Create("kurz"));
    }
}
