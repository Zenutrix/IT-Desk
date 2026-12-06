using System.Text;
using ITDesk.Core.Updates;
using ITDesk.Crypto;
using Xunit;

namespace ITDesk.Core.Tests;

public class UpdateTests
{
    [Theory]
    [InlineData("1.0.0", "1.0.1")]
    [InlineData("1.9.0", "1.10.0")]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.10")]
    [InlineData("1.0.0-alpha", "1.0.0-beta")]
    [InlineData("1.0.0-beta.9", "1.0.0")]
    [InlineData("v0.1.0", "0.2.0")]
    public void VersionOrder(string lower, string higher) =>
        Assert.True(AppVersion.Parse(lower) < AppVersion.Parse(higher));

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("1.x.0")]
    [InlineData("1.0.0-")]
    public void InvalidVersions(string text) => Assert.False(AppVersion.TryParse(text, out _));

    // Mindestversion von Dateien und Team-Datenbanken: eine Vorabversion von 0.1.0 hat das Format von 0.1.0.
    [Theory]
    [InlineData("0.1.0-beta.1", "0.1.0", true)]
    [InlineData("0.1.0", "0.1.0", true)]
    [InlineData("0.2.0-rc.1", "0.1.0", true)]
    [InlineData("0.0.9", "0.1.0", false)]
    [InlineData("0.1.0-beta.1", "0.1.1", false)]
    public void Prerelease_meets_minimum_of_its_release(string client, string minimum, bool expected) =>
        Assert.Equal(expected, AppVersion.Parse(client).MeetsMinimum(AppVersion.Parse(minimum)));

    [Fact]
    public void BuildMetadataIgnored() => Assert.Equal(AppVersion.Parse("1.2.3"), AppVersion.Parse("1.2.3+abc"));

    private static (string Pub, byte[] Json, byte[] Sig) Signed(ReleaseManifest m)
    {
        var (priv, pub) = UpdateSigning.GenerateKeyPair();
        var json = m.ToJson();
        var sig = Encoding.ASCII.GetBytes(Convert.ToBase64String(UpdateSigning.Sign(priv, json)));
        return (pub, json, sig);
    }

    private static ReleaseManifest Manifest(string version = "0.2.0", string channel = "stable", string url = "https://github.com/Zenutrix/IT-Desk/releases/download/v0.2.0/ITDesk-0.2.0-win-x64.zip") => new()
    {
        Version = version,
        Channel = channel,
        Assets = [new ReleaseAsset { Platform = "win-x64", Kind = AssetKind.Zip, FileName = "ITDesk-0.2.0-win-x64.zip", Url = url, Size = 5, Sha256 = new string('a', 64) }],
    };

    private static ReleaseValidator.Result? Validate(ReleaseManifest m, string installed = "0.1.0", string channel = "stable", string? tamper = null)
    {
        var (pub, json, sig) = Signed(m);
        if (tamper is not null) json = [.. json, .. Encoding.UTF8.GetBytes(tamper)];
        return ReleaseValidator.Validate(json, sig, (d, s) => UpdateSigning.Verify(pub, d, s), AppVersion.Parse(installed), channel, "win-x64");
    }

    [Fact]
    public void ValidUpdateAccepted()
    {
        var r = Validate(Manifest());
        Assert.NotNull(r);
        Assert.Equal("0.2.0", r.Version.ToString());
        Assert.NotNull(r.Asset);
    }

    [Fact]
    public void TamperedManifestRejected() =>
        Assert.Throws<UpdateException>(() => Validate(Manifest(), tamper: " "));

    [Fact]
    public void WrongKeyRejected()
    {
        var (_, json, sig) = Signed(Manifest());
        var (_, otherPub) = UpdateSigning.GenerateKeyPair();
        Assert.Throws<UpdateException>(() =>
            ReleaseValidator.Validate(json, sig, (d, s) => UpdateSigning.Verify(otherPub, d, s), AppVersion.Parse("0.1.0"), "stable", "win-x64"));
    }

    [Fact]
    public void NoDowngradeOrSameVersion()
    {
        Assert.Null(Validate(Manifest("0.1.0")));
        Assert.Null(Validate(Manifest("0.0.9")));
    }

    [Fact]
    public void BetaOnlyOnBetaChannel()
    {
        Assert.Null(Validate(Manifest("0.2.0-beta.1", "stable")));
        Assert.Throws<UpdateException>(() => Validate(Manifest("0.2.0-beta.1", "beta"), channel: "stable"));
        Assert.NotNull(Validate(Manifest("0.2.0-beta.1", "beta"), channel: "beta"));
    }

    [Theory]
    [InlineData("http://github.com/x.zip")]
    [InlineData("https://evil.example.com/x.zip")]
    public void ForeignOrInsecureUrlRejected(string url) =>
        Assert.Throws<UpdateException>(() => Validate(Manifest(url: url)));

    [Fact]
    public void AssetHashChecked()
    {
        var data = Encoding.UTF8.GetBytes("hello");
        var asset = new ReleaseAsset
        {
            Size = data.Length,
            Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data)),
        };
        Assert.True(asset.Matches(new MemoryStream(data)));
        Assert.False(asset.Matches(new MemoryStream(Encoding.UTF8.GetBytes("hellO"))));
    }
}
