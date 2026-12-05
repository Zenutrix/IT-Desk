using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ITDesk.Data.Server;
using Xunit;

namespace ITDesk.Core.Tests;

public class ServerReachabilityTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task Probe_Open_Port_Is_Reachable()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Assert.True(await ServerReachability.ProbeAsync("127.0.0.1", port, Timeout));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Probe_Closed_Port_Is_Unreachable()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        Assert.False(await ServerReachability.ProbeAsync("127.0.0.1", port, Timeout));
    }

    [Fact]
    public async Task Probe_Unresolvable_Host_Is_Unreachable()
    {
        var sw = Stopwatch.StartNew();
        Assert.False(await ServerReachability.ProbeAsync("nicht-vorhanden.invalid", 5432, Timeout));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4));
    }
}
