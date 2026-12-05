using System.Net;

namespace ITDesk.Core.Tests;

public class WakeOnLanTests
{
    [Theory]
    [InlineData("AA:BB:CC:DD:EE:FF")]
    [InlineData("aa-bb-cc-dd-ee-ff")]
    [InlineData("AABB.CCDD.EEFF")]
    [InlineData("aabbccddeeff")]
    public void Parses_Common_Formats(string text) =>
        Assert.Equal("AA:BB:CC:DD:EE:FF", WakeOnLan.FormatMac(WakeOnLan.ParseMac(text)!));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AA:BB:CC:DD:EE")]
    [InlineData("GG:BB:CC:DD:EE:FF")]
    [InlineData("AA:BB:CC:DD:EE:FF:00")]
    public void Rejects_Invalid(string? text) => Assert.Null(WakeOnLan.ParseMac(text));

    [Fact]
    public void Packet_Has_Sync_And_Sixteen_Repeats()
    {
        var mac = WakeOnLan.ParseMac("01:02:03:04:05:06")!;
        var p = WakeOnLan.BuildPacket(mac);
        Assert.Equal(102, p.Length);
        Assert.All(p[..6], b => Assert.Equal(0xFF, b));
        for (var i = 0; i < 16; i++) Assert.Equal(mac, p[(6 + i * 6)..(12 + i * 6)]);
    }

    [Fact]
    public void Broadcast_Defaults_And_Validates()
    {
        Assert.Equal(IPAddress.Broadcast, WakeOnLan.ParseBroadcast(null));
        Assert.Equal(IPAddress.Parse("192.168.1.255"), WakeOnLan.ParseBroadcast(" 192.168.1.255 "));
        Assert.Null(WakeOnLan.ParseBroadcast("nicht-ip"));
        Assert.Null(WakeOnLan.ParseBroadcast("ff02::1"));
    }

    [Fact]
    public async Task Port_Check_Reports_Open_Port()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Assert.Contains("offen", await NetworkProbe.CheckPortAsync("127.0.0.1", port));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void Clean_Host_Removes_Brackets() => Assert.Equal("::1", NetworkProbe.CleanHost(" [::1] "));
}
