using System.Globalization;

namespace ITDesk.Core;

public static class SshTarget
{
    /// <summary>Zerlegt „benutzer@host:port“ (IPv6 in eckigen Klammern).</summary>
    public static bool TryParse(string text, out string? user, out string host, out int? port)
    {
        user = null;
        port = null;
        host = text.Trim();
        var at = host.LastIndexOf('@');
        if (at >= 0)
        {
            user = host[..at];
            host = host[(at + 1)..];
            if (user.Length == 0) user = null;
        }

        var portText = "";
        if (host.StartsWith('['))
        {
            var end = host.IndexOf(']');
            if (end < 0) return false;
            if (end + 1 < host.Length)
            {
                if (host[end + 1] != ':') return false;
                portText = host[(end + 2)..];
            }
            host = host[..(end + 1)];
        }
        else if (host.Count(c => c == ':') == 1)
        {
            var colon = host.IndexOf(':');
            portText = host[(colon + 1)..];
            host = host[..colon];
        }

        if (portText.Length > 0)
        {
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var p) || p is < 1 or > 65535) return false;
            port = p;
        }
        return LaunchGuard.IsSafeHost(host) && LaunchGuard.IsSafeUser(user);
    }
}
