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
        // Fester öffentlicher Schlüssel und echte Signatur (einmalig erzeugt, privater Teil verworfen):
        // macOS kann keine neuen DSA-Schlüssel erzeugen, nur vorhandene importieren und prüfen.
        var blob = new SshKeyData("ssh-dss", [Hex(DssP), Hex(DssQ), Hex(DssG), Hex(DssY)]).GetBytes();
        var data = "Austausch-Hash"u8.ToArray();
        var signature = Convert.FromHexString(DssSignature);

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

    private static BigInteger Hex(string hex) => ToBig(Convert.FromHexString(hex));

    // DSA-1024-Testschlüssel (nur öffentlicher Teil) und SHA-1-Signatur über „Austausch-Hash“ (r‖s, je 20 Byte).
    private const string DssP = "EDA2750E50B0ED8737FA9845CE523BA49312765EBE9CA2D8958007ED6583FB9F2B411A6231B05549E022CE7C7A34601AC0235C79D9C1198B9EBB2224C01964C8871BE6D2EB4081E7159551B5B16CC28F5B9FDA77C6FDAB6635D55AA0B776B31740582F66795999D70DDAF62E1B415DCA9C0B5A6455E9D75E8AD3ACC07AD8696F";
    private const string DssQ = "F62DF1A023FE42E9462C0164C3CF1B67793F7A23";
    private const string DssG = "01658E9CCAD9F659708A9F055339CBB18A80E3DE1E7B9A8A8C7A48248635A167A47FDAAFF1F6EE47023587F8CA454A90BE7F5566534B6AF879EED3CB2375C9557966A3C9F90AA9584FB4102EB807197D2C8AB2D074ABC5173E70FE4CEFE36686BE7E42DB4E9829A87BC1CE6265E6D2F4BDC052671D955203CE6C2E7667D29E22";
    private const string DssY = "22A73F24D92DB7E46B4F5599466B9B610FEDAF0FFC12BB28EFE077A6738602C2825BB58A21BB1C34727D8BA24BDAF9F18A6EDD83D4BA58D38F7CD10F887120760EC3D86F6464F8EA213F7977441FCA81DB14321DB7FD87766BB589849D33145B8949B37106C6E163F07F5EDB9859CAE8EEA0AA45EF96F5B20137ED67D5DF04F8";
    private const string DssSignature = "4BEEDFA84BD19F0A4C15B86B797415D2C59D90562462B8B97CDF04078CF241B1A1F8251CEDAAEDA9";
}
