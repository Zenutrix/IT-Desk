using ITDesk.Protocols.Ssh;
using Xunit;

namespace ITDesk.Core.Tests;

public class RemotePathTests
{
    [Theory]
    [InlineData("/", "etc", "/etc")]
    [InlineData("/home/admin", "x.txt", "/home/admin/x.txt")]
    [InlineData("/home/admin/", "x.txt", "/home/admin/x.txt")]
    public void Combine(string dir, string name, string expected) => Assert.Equal(expected, RemotePath.Combine(dir, name));

    [Theory]
    [InlineData("/", "/")]
    [InlineData("/etc", "/")]
    [InlineData("/home/admin", "/home")]
    [InlineData("/home/admin/", "/home")]
    public void Parent(string path, string expected) => Assert.Equal(expected, RemotePath.Parent(path));

    [Theory]
    [InlineData("ok.txt", true)]
    [InlineData("..", false)]
    [InlineData(".", false)]
    [InlineData("a/b", false)]
    [InlineData("  ", false)]
    public void ValidName(string name, bool valid) => Assert.Equal(valid, RemotePath.IsValidName(name));

    [Theory]
    [InlineData("config.txt", "config.txt")]
    [InlineData("../../evil", "evil")]
    [InlineData("a:b", "a_b")]
    [InlineData("..", "download")]
    public void SafeLocalName(string remote, string expected)
    {
        if (!OperatingSystem.IsWindows() && remote == "a:b") return; // ':' ist nur unter Windows ungültig
        Assert.Equal(expected, RemotePath.SafeLocalName(remote));
    }

    [Fact]
    public void Permissions()
    {
        Assert.Equal("drwxr-xr-x", RemotePath.FormatPermissions(true, false, 0b111_101_101));
        Assert.Equal("-rw-------", RemotePath.FormatPermissions(false, false, 0b110_000_000));
    }
}
