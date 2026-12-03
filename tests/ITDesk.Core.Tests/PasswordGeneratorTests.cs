namespace ITDesk.Core.Tests;

public class PasswordGeneratorTests
{
    [Fact]
    public void Contains_every_selected_group_and_has_requested_length()
    {
        for (var i = 0; i < 200; i++)
        {
            var pw = PasswordGenerator.Generate(new PasswordOptions(Length: 8));
            Assert.Equal(8, pw.Length);
            Assert.Contains(pw, char.IsUpper);
            Assert.Contains(pw, char.IsLower);
            Assert.Contains(pw, char.IsDigit);
            Assert.Contains(pw, c => !char.IsLetterOrDigit(c));
        }
    }

    [Fact]
    public void Respects_disabled_groups_and_ambiguous_filter()
    {
        var pw = PasswordGenerator.Generate(new PasswordOptions(Length: 128, Upper: false, Symbols: false, AvoidAmbiguous: true));
        Assert.DoesNotContain(pw, char.IsUpper);
        Assert.DoesNotContain(pw, c => !char.IsLetterOrDigit(c));
        Assert.DoesNotContain(pw, c => "Il1O0o".Contains(c));
    }

    [Fact]
    public void Clamps_length_and_rejects_empty_selection()
    {
        Assert.Equal(PasswordOptions.MinLength, PasswordGenerator.Generate(new PasswordOptions(Length: 1)).Length);
        Assert.Equal(PasswordOptions.MaxLength, PasswordGenerator.Generate(new PasswordOptions(Length: 9999)).Length);
        Assert.Throws<ArgumentException>(() => PasswordGenerator.Generate(new PasswordOptions(Upper: false, Lower: false, Digits: false, Symbols: false)));
    }

    [Fact]
    public void Entropy_grows_with_length()
    {
        Assert.True(PasswordGenerator.EntropyBits(new PasswordOptions(Length: 20)) > PasswordGenerator.EntropyBits(new PasswordOptions(Length: 12)));
        Assert.Equal(0, PasswordGenerator.EntropyBits(new PasswordOptions(Upper: false, Lower: false, Digits: false, Symbols: false)));
    }
}
