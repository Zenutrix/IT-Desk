using System.Net.Sockets;

namespace ITDesk.Data.Server;

/// <summary>
/// Prüft ohne Anmeldung, ob der Datenbankserver einer Datenquelle erreichbar ist (TCP-Verbindung auf Host:Port).
/// Für den Zustandspunkt nicht aktiver Datenquellen; es werden keine Zugangsdaten gesendet.
/// </summary>
public static class ServerReachability
{
    public static async Task<bool> ProbeAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535) return false;
        // localhost wie beim Verbinden auf IPv4 abbilden (SQL-Server-Treiber erreicht localhost nur über IPv4).
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) host = "127.0.0.1";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (Exception)
        {
            // Nicht auflösbar, abgelehnt, Zeitüberschreitung, abgebrochen: alles gilt als nicht erreichbar.
            return false;
        }
    }
}
