using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace ITDesk.Core;

/// <summary>Wake-on-LAN: „Magic Packet“ (6 × FF, dann 16 × die MAC-Adresse) per UDP-Broadcast.</summary>
public static class WakeOnLan
{
    public const int DefaultPort = 9;

    /// <summary>MAC-Adresse aus „AA:BB:CC:DD:EE:FF“, „AA-BB-…“, „AABB.CCDD.EEFF“ oder „AABBCCDDEEFF“; null, wenn ungültig.</summary>
    public static byte[]? ParseMac(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var hex = new string(text.Where(c => c is not (':' or '-' or '.' or ' ')).ToArray());
        if (hex.Length != 12 || !hex.All(char.IsAsciiHexDigit)) return null;
        var mac = new byte[6];
        for (var i = 0; i < 6; i++) mac[i] = byte.Parse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return mac;
    }

    public static string FormatMac(byte[] mac) => string.Join(':', mac.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

    public static byte[] BuildPacket(byte[] mac)
    {
        ArgumentNullException.ThrowIfNull(mac);
        if (mac.Length != 6) throw new ArgumentException("MAC-Adresse muss 6 Byte lang sein.", nameof(mac));
        var packet = new byte[6 + 16 * 6];
        Array.Fill(packet, (byte)0xFF, 0, 6);
        for (var i = 0; i < 16; i++) mac.CopyTo(packet, 6 + i * 6);
        return packet;
    }

    /// <summary>Broadcast-Ziel: eingetragene Adresse (z. B. 192.168.1.255 für ein anderes Netz) oder 255.255.255.255.</summary>
    public static IPAddress? ParseBroadcast(string? text) =>
        string.IsNullOrWhiteSpace(text) ? IPAddress.Broadcast
        : IPAddress.TryParse(text.Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork ? ip : null;

    /// <summary>Sendet das Paket dreimal (UDP kann verloren gehen).</summary>
    public static async Task SendAsync(byte[] mac, IPAddress broadcast, int port = DefaultPort, CancellationToken ct = default)
    {
        var packet = BuildPacket(mac);
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        for (var i = 0; i < 3; i++)
        {
            await udp.SendAsync(packet, new IPEndPoint(broadcast, port), ct).ConfigureAwait(false);
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }
}
