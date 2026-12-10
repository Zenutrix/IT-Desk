using ITDesk.Protocols.Ssh;
using Xunit;

namespace ITDesk.Core.Tests;

/// <summary>Externes SSH-Terminal: Jump-Hosts, Weiterleitungen, Schlüsseldatei und Agent wie bei OpenSSH – ohne Argument-Injection.</summary>
public class ExternalSshArgsTests
{
    private static Entry Target() => new() { Name = "Ziel", Type = ConnectionType.Ssh, Host = "10.0.0.5", Username = "admin" };

    [Fact]
    public void Einfach_nur_Ziel()
    {
        var args = ExternalSshLauncher.BuildArgs(Target(), [], out var error);
        Assert.Null(error);
        Assert.Equal(["admin@10.0.0.5"], args);
    }

    [Fact]
    public void Jump_Hosts_als_ProxyJump_Kette()
    {
        var e = Target();
        e.Port = 2222;
        ResolvedHop[] hops = [new("bastion.example", 22, "jump", null), new("10.0.0.1", 2200, null, null)];
        var args = ExternalSshLauncher.BuildArgs(e, hops, out var error);
        Assert.Null(error);
        Assert.Equal(["-p", "2222", "-J", "jump@bastion.example,10.0.0.1:2200", "admin@10.0.0.5"], args);
    }

    [Fact]
    public void Weiterleitungen_Agent_und_Schluesseldatei()
    {
        var e = Target();
        e.PortForwards =
        [
            new PortForward { Kind = PortForwardKind.Local, BindAddress = "127.0.0.1", ListenPort = 8080, TargetHost = "intranet", TargetPort = 80 },
            new PortForward { Kind = PortForwardKind.Remote, BindAddress = "127.0.0.1", ListenPort = 9000, TargetHost = "localhost", TargetPort = 3000 },
            new PortForward { Kind = PortForwardKind.Dynamic, BindAddress = "127.0.0.1", ListenPort = 1080 },
        ];
        e.Set(EntryOptions.SshAgentForwarding, "1");
        e.SshExtras = new SshExtras { KeyFilePath = @"C:\Keys\id ed25519" };
        var args = ExternalSshLauncher.BuildArgs(e, [], out var error);
        Assert.Null(error);
        Assert.Equal(["-A", "-i", @"C:\Keys\id ed25519",
            "-L", "127.0.0.1:8080:intranet:80", "-R", "127.0.0.1:9000:localhost:3000", "-D", "127.0.0.1:1080",
            "admin@10.0.0.5"], args);
    }

    [Fact]
    public void IPv6_in_Weiterleitungen_in_Klammern()
    {
        var e = Target();
        e.PortForwards = [new PortForward { Kind = PortForwardKind.Local, BindAddress = "::1", ListenPort = 5432, TargetHost = "fd00::5", TargetPort = 5432 }];
        var args = ExternalSshLauncher.BuildArgs(e, [], out _);
        Assert.Contains("[::1]:5432:[fd00::5]:5432", args);
    }

    [Theory]
    [InlineData("-oProxyCommand=calc", null)]
    [InlineData("bastion", "-x")]
    public void Unsichere_Jump_Hosts_werden_abgelehnt(string host, string? user)
    {
        var args = ExternalSshLauncher.BuildArgs(Target(), [new ResolvedHop(host, 22, user, null)], out var error);
        Assert.NotNull(error);
        Assert.Empty(args);
    }

    [Fact]
    public void Ungueltige_Weiterleitung_wird_abgelehnt()
    {
        var e = Target();
        e.PortForwards = [new PortForward { Kind = PortForwardKind.Local, ListenPort = 8080, TargetHost = "-oX", TargetPort = 80 }];
        ExternalSshLauncher.BuildArgs(e, [], out var error);
        Assert.NotNull(error);
    }

    [Fact]
    public void Schluesseldatei_mit_Anfuehrungszeichen_wird_abgelehnt()
    {
        var e = Target();
        e.SshExtras = new SshExtras { KeyFilePath = "/tmp/a\"; rm -rf ~" };
        ExternalSshLauncher.BuildArgs(e, [], out var error);
        Assert.NotNull(error);
    }
}
