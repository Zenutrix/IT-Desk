using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ITDesk.Core;

/// <summary>Einfache Netzwerkprüfung für einen Eintrag: Ping, TCP-Port, Traceroute. Liefert lesbare Zeilen.</summary>
public static class NetworkProbe
{
    public const int MaxHops = 30;

    /// <summary>Host ohne eckige Klammern (IPv6) und ohne Leerzeichen.</summary>
    public static string CleanHost(string host) => host.Trim().TrimStart('[').TrimEnd(']');

    public static async IAsyncEnumerable<string> PingAsync(string host, int count = 4,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        using var ping = new Ping();
        int ok = 0;
        var times = new List<long>();
        for (var i = 0; i < count && !ct.IsCancellationRequested; i++)
        {
            string line;
            try
            {
                var reply = await ping.SendPingAsync(CleanHost(host), TimeSpan.FromSeconds(2), cancellationToken: ct).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                {
                    ok++;
                    times.Add(reply.RoundtripTime);
                    line = $"Antwort von {reply.Address}: Zeit={reply.RoundtripTime} ms";
                }
                else line = $"Keine Antwort ({Describe(reply.Status)})";
            }
            catch (PingException ex) { line = $"Fehler: {ex.InnerException?.Message ?? ex.Message}"; }
            catch (OperationCanceledException) { yield break; }
            yield return line;
            if (i + 1 < count) await Task.Delay(500, ct).ConfigureAwait(false);
        }
        yield return ok == 0
            ? $"Ping: 0 von {count} beantwortet."
            : $"Ping: {ok} von {count} beantwortet, Mittel {times.Average().ToString("0", CultureInfo.InvariantCulture)} ms.";
    }

    /// <summary>Baut eine TCP-Verbindung auf und schließt sie gleich wieder.</summary>
    public static async Task<string> CheckPortAsync(string host, int port, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var tcp = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(CleanHost(host), port, timeout.Token).ConfigureAwait(false);
            return $"Port {port}: offen (Verbindung in {sw.ElapsedMilliseconds} ms).";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"Port {port}: keine Antwort innerhalb von 5 s (gefiltert oder Host nicht erreichbar).";
        }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => $"Port {port}: geschlossen (Verbindung abgelehnt).",
                SocketError.HostNotFound or SocketError.NoData => "Host nicht gefunden (DNS).",
                _ => $"Port {port}: {ex.Message}",
            };
        }
    }

    /// <summary>Traceroute über Ping mit steigender TTL.</summary>
    public static async IAsyncEnumerable<string> TraceAsync(string host,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        IPAddress target;
        string? error = null;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(CleanHost(host), ct).ConfigureAwait(false);
            target = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
        }
        catch (Exception ex) when (ex is SocketException or IndexOutOfRangeException)
        {
            target = IPAddress.None;
            error = "Host nicht gefunden (DNS).";
        }
        if (error is not null) { yield return error; yield break; }

        using var ping = new Ping();
        var buffer = new byte[32];
        for (var ttl = 1; ttl <= MaxHops && !ct.IsCancellationRequested; ttl++)
        {
            string line;
            var done = false;
            try
            {
                var reply = await ping.SendPingAsync(target, TimeSpan.FromSeconds(2), buffer, new PingOptions(ttl, true), ct).ConfigureAwait(false);
                line = reply.Status switch
                {
                    IPStatus.Success => $"{ttl,2}  {reply.Address}  {reply.RoundtripTime} ms  (Ziel erreicht)",
                    IPStatus.TtlExpired or IPStatus.TimeExceeded => $"{ttl,2}  {reply.Address}",
                    _ => $"{ttl,2}  *",
                };
                done = reply.Status == IPStatus.Success;
            }
            catch (PingException) { line = $"{ttl,2}  *"; }
            catch (OperationCanceledException) { yield break; }
            yield return line;
            if (done) yield break;
        }
    }

    private static string Describe(IPStatus status) => status switch
    {
        IPStatus.TimedOut => "Zeitüberschreitung",
        IPStatus.DestinationHostUnreachable => "Host nicht erreichbar",
        IPStatus.DestinationNetworkUnreachable => "Netz nicht erreichbar",
        _ => status.ToString(),
    };
}
