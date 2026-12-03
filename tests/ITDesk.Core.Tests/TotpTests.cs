using System.Text;

namespace ITDesk.Core.Tests;

public class TotpTests
{
    // Testvektoren aus RFC 6238, Anhang B (8 Stellen).
    [Theory]
    [InlineData(59, "SHA1", "94287082")]
    [InlineData(1111111109, "SHA1", "07081804")]
    [InlineData(1234567890, "SHA1", "89005924")]
    [InlineData(59, "SHA256", "46119246")]
    [InlineData(1111111111, "SHA256", "67062674")]
    [InlineData(59, "SHA512", "90693936")]
    [InlineData(2000000000, "SHA512", "38618901")]
    public void Matches_rfc6238_vectors(long unix, string algorithm, string expected)
    {
        var key = algorithm switch
        {
            "SHA256" => "12345678901234567890123456789012",
            "SHA512" => "1234567890123456789012345678901234567890123456789012345678901234",
            _ => "12345678901234567890",
        };
        var secret = Totp.Base32Encode(Encoding.ASCII.GetBytes(key));
        var totp = Totp.TryParse($"otpauth://totp/Test?secret={secret}&algorithm={algorithm}&digits=8", out var error);
        Assert.Null(error);
        Assert.Equal(expected, totp!.Compute(DateTimeOffset.FromUnixTimeSeconds(unix)));
    }

    [Fact]
    public void Parses_label_issuer_and_roundtrips_uri()
    {
        var totp = Totp.TryParse("otpauth://totp/Beispiel%20AG:admin@example.org?secret=JBSWY3DPEHPK3PXP&period=60", out _)!;
        Assert.Equal("Beispiel AG", totp.Issuer);
        Assert.Equal("admin@example.org", totp.Account);
        Assert.Equal(60, totp.Period);

        var again = Totp.TryParse(totp.ToUri(), out _)!;
        Assert.Equal(totp.Secret, again.Secret);
        Assert.Equal(totp.Issuer, again.Issuer);
        Assert.Equal(totp.Period, again.Period);
    }

    [Fact]
    public void Accepts_plain_base32_with_spaces_and_rejects_garbage()
    {
        Assert.NotNull(Totp.TryParse("jbsw y3dp ehpk 3pxp", out _));
        Assert.Null(Totp.TryParse("kein-geheimnis!", out var e1));
        Assert.NotNull(e1);
        Assert.Null(Totp.TryParse("otpauth://hotp/x?secret=JBSWY3DPEHPK3PXP&counter=1", out var e2));
        Assert.Contains("HOTP", e2);
    }

    [Theory]
    [InlineData("Verification code:", true)]
    [InlineData("Enter OTP: ", true)]
    [InlineData("Password:", false)]
    [InlineData("One-time password: ", true)]
    public void Detects_otp_prompts(string prompt, bool expected) => Assert.Equal(expected, Totp.LooksLikeOtpPrompt(prompt));
}
