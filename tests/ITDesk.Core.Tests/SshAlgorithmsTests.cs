using System.Numerics;
using System.Security.Cryptography;
using ITDesk.Protocols.Ssh;
using Renci.SshNet;
using Renci.SshNet.Security;

namespace ITDesk.Core.Tests;

public class SshAlgorithmsTests
{
    private static ConnectionInfo NewInfo() => new("host", "user", new PasswordAuthenticationMethod("user", "x"));

    [Fact]
    public void Default_Removes_Legacy_Algorithms()
    {
        var info = NewInfo();
        SshAlgorithms.Apply(info, allowLegacy: false);

        Assert.DoesNotContain("diffie-hellman-group1-sha1", info.KeyExchangeAlgorithms.Keys);
        Assert.DoesNotContain("diffie-hellman-group14-sha1", info.KeyExchangeAlgorithms.Keys);
        Assert.DoesNotContain("ssh-rsa", info.HostKeyAlgorithms.Keys);
        Assert.DoesNotContain("3des-cbc", info.Encryptions.Keys);
        Assert.DoesNotContain("aes128-cbc", info.Encryptions.Keys);
        Assert.DoesNotContain("hmac-sha1", info.HmacAlgorithms.Keys);
        Assert.DoesNotContain("hmac-md5", info.HmacAlgorithms.Keys);
        Assert.DoesNotContain("ssh-dss", info.HostKeyAlgorithms.Keys);
        // Moderne Verfahren bleiben
        Assert.Contains("curve25519-sha256", info.KeyExchangeAlgorithms.Keys);
        Assert.Contains("rsa-sha2-256", info.HostKeyAlgorithms.Keys);
        Assert.Contains("ssh-ed25519", info.HostKeyAlgorithms.Keys);
        Assert.Contains("aes256-ctr", info.Encryptions.Keys);
        Assert.Contains("hmac-sha2-256", info.HmacAlgorithms.Keys);
    }

    [Fact]
    public void Legacy_Adds_Md5_And_Dss_After_Modern()
    {
        var info = NewInfo();
        SshAlgorithms.Apply(info, allowLegacy: true);

        Assert.Contains("diffie-hellman-group1-sha1", info.KeyExchangeAlgorithms.Keys);
        Assert.Contains("ssh-rsa", info.HostKeyAlgorithms.Keys);
        Assert.Contains("3des-cbc", info.Encryptions.Keys);
        Assert.Equal("hmac-md5", info.HmacAlgorithms.Keys.Last());
        Assert.Equal("ssh-dss", info.HostKeyAlgorithms.Keys.Last());
        Assert.Equal(128, info.HmacAlgorithms["hmac-md5"].KeySize);
        // Moderne Verfahren stehen vorn
        Assert.NotEqual("ssh-dss", info.HostKeyAlgorithms.Keys.First());
    }

    [Fact]
    public void Legacy_Twice_Does_Not_Throw()
    {
        var info = NewInfo();
        SshAlgorithms.Apply(info, true);
        SshAlgorithms.Apply(info, true);
        Assert.Single(info.HmacAlgorithms.Keys, k => k == "hmac-md5");
    }

    [Fact]
    public void Dss_Host_Key_Verifies_Real_Signature()
    {
        using var dsa = DSA.Create(1024);
        var p = dsa.ExportParameters(false);
        var blob = new SshKeyData("ssh-dss", [ToBig(p.P!), ToBig(p.Q!), ToBig(p.G!), ToBig(p.Y!)]).GetBytes();
        var data = "Austausch-Hash"u8.ToArray();
        var signature = dsa.SignData(data, HashAlgorithmName.SHA1, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        var info = NewInfo();
        SshAlgorithms.Apply(info, true);
        var host = info.HostKeyAlgorithms["ssh-dss"](blob);

        Assert.Equal("ssh-dss", host.Name);
        Assert.Equal(1024, host.Key.KeyLength);
        Assert.True(host.Key.VerifySignature(data, signature));

        signature[5] ^= 0x01;
        Assert.False(host.Key.VerifySignature(data, signature));
        Assert.False(host.Key.VerifySignature(data, new byte[12]));
    }

    [Theory]
    [InlineData("No matching key exchange algorithm (server offers diffie-hellman-group1-sha1).", true)]
    [InlineData("No matching host key algorithm.", true)]
    [InlineData("An established connection was aborted by the server.", false)]
    public void Detects_Negotiation_Failure(string message, bool expected) =>
        Assert.Equal(expected, SshAlgorithms.IsNegotiationFailure(new InvalidOperationException(message)));

    [Fact]
    public void Legacy_Flag_Survives_Codec()
    {
        var x = new SshExtras { AllowLegacyAlgorithms = true };
        Assert.False(x.IsEmpty);
        Assert.True(x.Clone().AllowLegacyAlgorithms);
    }

    private static BigInteger ToBig(byte[] bytes) => new(bytes, isUnsigned: true, isBigEndian: true);
}
