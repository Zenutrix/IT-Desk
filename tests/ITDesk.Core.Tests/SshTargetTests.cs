namespace ITDesk.Core.Tests;

public class SshTargetTests
{
    [Theory]
    [InlineData("server", null, "server", null)]
    [InlineData("root@server.example", "root", "server.example", null)]
    [InlineData("admin@192.0.2.10:2222", "admin", "192.0.2.10", 2222)]
    [InlineData("[2001:db8::1]:22", null, "[2001:db8::1]", 22)]
    [InlineData("user@2001:db8::1", "user", "2001:db8::1", null)]
    [InlineData(@"domain\user@host", @"domain\user", "host", null)]
    public void ParsesValidTargets(string text, string? user, string host, int? port)
    {
        Assert.True(SshTarget.TryParse(text, out var u, out var h, out var p));
        Assert.Equal((user, host, port), (u, h, p));
    }

    [Theory]
    [InlineData("host:0")]
    [InlineData("host:70000")]
    [InlineData("host:abc")]
    [InlineData("-oProxyCommand=calc")]
    [InlineData("-l@host")]
    [InlineData("user@host;rm")]
    [InlineData("[::1")]
    [InlineData("")]
    public void RejectsInvalidTargets(string text) => Assert.False(SshTarget.TryParse(text, out _, out _, out _));
}
