namespace ITDesk.Core.Tests;

public class TwoFactorLockTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 10, 0, 15, TimeSpan.Zero);

    private static string CodeAt(TwoFactorConfig c, DateTimeOffset t) => Totp.TryParse(c.Secret, out _)!.Compute(t);

    [Fact]
    public void Create_Gives_Secret_Recovery_And_Key()
    {
        var (config, codes) = TwoFactorLock.Create();
        Assert.Equal(32, config.Secret.Length); // 20 Byte Base32
        Assert.Equal(TwoFactorLock.RecoveryCount, codes.Count);
        Assert.Equal(TwoFactorLock.RecoveryCount, config.RecoveryHashes.Count);
        Assert.All(codes, c => Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", c));
        Assert.Equal(codes.Count, codes.Distinct().Count());
        Assert.DoesNotContain(codes, c => config.RecoveryHashes.Contains(c)); // nur Hashes gespeichert
        Assert.Equal(32, Convert.FromBase64String(config.CredentialKey).Length);
    }

    [Fact]
    public void Current_Code_Is_Accepted_Once()
    {
        var (config, _) = TwoFactorLock.Create();
        var code = CodeAt(config, Now);
        Assert.Equal(TwoFactorOutcome.Ok, TwoFactorLock.Check(config, code, Now));
        Assert.Equal(TwoFactorOutcome.Reused, TwoFactorLock.Check(config, code, Now));
    }

    [Fact]
    public void Neighbouring_Steps_Are_Tolerated_But_Not_Older()
    {
        var (config, _) = TwoFactorLock.Create();
        Assert.Equal(TwoFactorOutcome.Ok, TwoFactorLock.Check(config, CodeAt(config, Now.AddSeconds(-30)), Now));
        var (c2, _) = TwoFactorLock.Create();
        Assert.Equal(TwoFactorOutcome.Ok, TwoFactorLock.Check(c2, CodeAt(c2, Now.AddSeconds(30)), Now));
        var (c3, _) = TwoFactorLock.Create();
        Assert.Equal(TwoFactorOutcome.Wrong, TwoFactorLock.Check(c3, CodeAt(c3, Now.AddMinutes(-3)), Now));
    }

    [Fact]
    public void Code_With_Spaces_Is_Accepted()
    {
        var (config, _) = TwoFactorLock.Create();
        var code = CodeAt(config, Now);
        Assert.Equal(TwoFactorOutcome.Ok, TwoFactorLock.Check(config, code[..3] + " " + code[3..], Now));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("12345")]
    [InlineData("abcdef")]
    [InlineData("ABCD-EFGH")]
    public void Garbage_Is_Wrong(string? input)
    {
        var (config, _) = TwoFactorLock.Create();
        Assert.Equal(TwoFactorOutcome.Wrong, TwoFactorLock.Check(config, input, Now));
    }

    [Fact]
    public void Recovery_Code_Works_Once_Case_Insensitive()
    {
        var (config, codes) = TwoFactorLock.Create();
        Assert.Equal(TwoFactorOutcome.OkRecovery, TwoFactorLock.Check(config, codes[3].ToLowerInvariant(), Now));
        Assert.Equal(TwoFactorLock.RecoveryCount - 1, config.RecoveryHashes.Count);
        Assert.Equal(TwoFactorOutcome.Wrong, TwoFactorLock.Check(config, codes[3], Now));
        Assert.Equal(TwoFactorOutcome.OkRecovery, TwoFactorLock.Check(config, codes[4].Replace("-", ""), Now));
    }

    [Fact]
    public void Setup_Key_And_Uri()
    {
        var (config, _) = TwoFactorLock.Create();
        var key = TwoFactorLock.SetupKey(config);
        Assert.Equal(config.Secret, key.Replace(" ", ""));
        Assert.Equal(8, key.Split(' ').Length);
        var uri = TwoFactorLock.SetupUri(config, "Thomas PC");
        Assert.StartsWith("otpauth://totp/IT-Desk%3AThomas%20PC?secret=", uri);
        Assert.Equal(config.Secret, Totp.Base32Encode(Totp.TryParse(uri, out _)!.Secret));
    }
}
