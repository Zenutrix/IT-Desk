using ITDesk.Core;

namespace ITDesk.Core.Tests;

public class LaunchGuardTests
{
    [Theory]
    [InlineData("192.0.2.10")]
    [InlineData("server.firma.local")]
    [InlineData("fe80::1")]
    [InlineData("[2001:db8::1]")]
    [InlineData("host_name-01")]
    public void Valid_hosts_are_accepted(string host) => Assert.True(LaunchGuard.IsSafeHost(host));

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("host; calc.exe")]
    [InlineData("host & whoami")]
    [InlineData("host\" -o ProxyCommand=evil")]
    [InlineData("-oProxyCommand=evil")]
    [InlineData("-oProxyCommand")]
    [InlineData("host$(id)")]
    [InlineData("host`id`")]
    public void Dangerous_hosts_are_rejected(string host) => Assert.False(LaunchGuard.IsSafeHost(host));

    [Theory]
    [InlineData("-oProxyCommand", false)]
    [InlineData("admin", true)]
    [InlineData("FIRMA\\admin", true)]
    [InlineData("admin@firma.local", true)]
    [InlineData("admin; rm -rf /", false)]
    [InlineData("admin\" & calc", false)]
    public void Usernames(string user, bool ok) => Assert.Equal(ok, LaunchGuard.IsSafeUser(user));
}
