using ITDesk.Protocols.Ssh;

namespace ITDesk.Core.Tests;

public class KnownHostsTests
{
    [Fact]
    public void TrustOnFirstUseAndDetectChange()
    {
        var path = Path.Combine(Path.GetTempPath(), $"itdesk-known-{Guid.NewGuid():N}.json");
        try
        {
            var key = new HostKeyInfo("Server.Example", 22, "ssh-ed25519", "SHA256:abc", 256);
            var store = new KnownHostsStore(path);
            Assert.Equal(HostKeyStatus.Unknown, store.Check(key));
            store.Trust(key);

            var reloaded = new KnownHostsStore(path);
            Assert.Equal(HostKeyStatus.Trusted, reloaded.Check(key with { Host = "server.example" }));
            Assert.Equal(HostKeyStatus.Changed, reloaded.Check(key with { Fingerprint = "SHA256:xyz" }));
            Assert.Equal("SHA256:abc", reloaded.KnownFingerprint(key));
            Assert.Equal(HostKeyStatus.Unknown, reloaded.Check(key with { Port = 2222 }));
            Assert.Equal(HostKeyStatus.Unknown, reloaded.Check(key with { KeyType = "rsa-sha2-512" }));

            reloaded.Trust(key with { Fingerprint = "SHA256:xyz" });
            Assert.Equal(HostKeyStatus.Trusted, new KnownHostsStore(path).Check(key with { Fingerprint = "SHA256:xyz" }));
            Assert.Equal(HostKeyStatus.Changed, new KnownHostsStore(path).Check(key));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
