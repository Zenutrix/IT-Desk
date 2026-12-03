using System.Diagnostics;
using ITDesk.Core;

namespace ITDesk.Protocols.Web;

/// <summary>Öffnet Web-Sitzungen im Standardbrowser. Der eingebettete Browser-Tab mit Auto-Login folgt später.</summary>
public sealed class BrowserLauncher : IConnectionLauncher
{
    public ConnectionType Type => ConnectionType.Web;

    public static Uri? Normalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();
        if (!url.Contains("://")) url = "https://" + url;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri : null;
    }

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        var uri = Normalize(entry.Url ?? entry.Host);
        if (uri is null) return Task.FromResult(LaunchResult.Fail("Ungültige oder fehlende URL (nur http/https)."));

        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        return Task.FromResult(new LaunchResult(true, $"{uri.Host} im Browser geöffnet."));
    }
}
