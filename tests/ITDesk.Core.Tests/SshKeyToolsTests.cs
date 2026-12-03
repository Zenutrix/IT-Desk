using ITDesk.Protocols.Ssh;

namespace ITDesk.Core.Tests;

public class SshKeyToolsTests
{
    [Fact]
    public void Generated_ed25519_key_is_readable_by_ssh_net()
    {
        var pem = SshKeyTools.GenerateEd25519("it-desk test");
        Assert.StartsWith("-----BEGIN OPENSSH PRIVATE KEY-----", pem);

        var details = SshKeyTools.Inspect(pem, null, "it-desk test");
        Assert.Equal("ssh-ed25519", details.KeyType);
        Assert.StartsWith("SHA256:", details.Fingerprint);
        Assert.Equal(50, details.Fingerprint.Length); // "SHA256:" + 43 Zeichen
        Assert.StartsWith("ssh-ed25519 AAAA", details.PublicKeyLine);
        Assert.EndsWith(" it-desk test", details.PublicKeyLine);

        // Zwei Schlüssel sind verschieden
        Assert.NotEqual(details.Fingerprint, SshKeyTools.Inspect(SshKeyTools.GenerateEd25519("x"), null).Fingerprint);
    }

    [Fact]
    public void Rejects_public_keys_and_garbage()
    {
        Assert.Throws<SshKeyException>(() => SshKeyTools.Inspect("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIB user@host", null));
        Assert.Throws<SshKeyException>(() => SshKeyTools.Inspect("kein schlüssel", null));
        Assert.Throws<SshKeyException>(() => SshKeyTools.Inspect("", null));
    }
}
