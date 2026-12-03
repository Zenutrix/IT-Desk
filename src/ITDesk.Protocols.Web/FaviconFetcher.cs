using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;

namespace ITDesk.Protocols.Web;

/// <summary>Favicon konnte nicht geladen werden. <see cref="IsCertificateError"/>: TLS-Zertifikat nicht vertrauenswürdig.</summary>
public sealed class FaviconException(string message, bool isCertificateError = false) : Exception(message)
{
    public bool IsCertificateError { get; } = isCertificateError;
}

/// <summary>
/// Lädt das Favicon einer Webseite – nur auf ausdrücklichen Klick des Benutzers.
/// Sicherheitsgrenzen: nur http/https, keine Cookies, Zeitlimit, Größenlimit, kein SVG (wird nicht gerendert),
/// Zertifikatsprüfung standardmäßig aktiv (abschaltbar nur nach Rückfrage, z. B. für Firewalls mit eigenem Zertifikat).
/// </summary>
public static partial class FaviconFetcher
{
    public const int MaxImageBytes = 512 * 1024;
    private const int MaxHtmlBytes = 512 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    /// <summary>Liefert die Bilddaten (PNG/ICO/JPEG/GIF/BMP/WebP) des besten gefundenen Favicons.</summary>
    public static async Task<byte[]> FetchAsync(Uri page, bool ignoreCertificateErrors, CancellationToken ct = default)
    {
        if (page.Scheme != Uri.UriSchemeHttps && page.Scheme != Uri.UriSchemeHttp)
            throw new FaviconException("Nur http- und https-Adressen werden unterstützt.");

        using var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = Timeout,
        };
        if (ignoreCertificateErrors)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;

        using var http = new HttpClient(handler) { Timeout = Timeout };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("IT-Desk", "0.1"));

        var candidates = new List<Uri>();
        try
        {
            var (html, baseUri) = await GetHtmlAsync(http, page, ct);
            candidates.AddRange(FindIconLinks(html, baseUri));
            candidates.Add(new Uri(baseUri, "/favicon.ico"));
        }
        catch (HttpRequestException ex) when (IsCertificateProblem(ex))
        {
            throw new FaviconException("Das Zertifikat der Seite ist nicht vertrauenswürdig (z. B. selbst signiert).", isCertificateError: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Seite selbst nicht ladbar → wenigstens /favicon.ico versuchen
            candidates.Add(new Uri(page, "/favicon.ico"));
        }

        foreach (var url in candidates.Distinct())
        {
            if (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp) continue;
            try
            {
                if (await GetImageAsync(http, url, ct) is { } data) return data;
            }
            catch (HttpRequestException ex) when (IsCertificateProblem(ex))
            {
                throw new FaviconException("Das Zertifikat der Seite ist nicht vertrauenswürdig (z. B. selbst signiert).", isCertificateError: true);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FaviconException) { /* nächster Kandidat */ }
        }

        throw new FaviconException("Kein Favicon gefunden.");
    }

    /// <summary>Sucht &lt;link rel="icon" …&gt; im HTML; größere Symbole (apple-touch-icon, PNG) zuerst.</summary>
    public static IReadOnlyList<Uri> FindIconLinks(string html, Uri baseUri)
    {
        var found = new List<(Uri Url, int Rank)>();
        foreach (Match tag in LinkTag().Matches(html))
        {
            var attrs = tag.Value;
            var rel = Attr(attrs, "rel")?.ToLowerInvariant();
            var href = Attr(attrs, "href");
            if (rel is null || href is null || !rel.Contains("icon")) continue;
            if (rel.Contains("mask-icon")) continue; // einfarbige SVG-Maske
            if (!Uri.TryCreate(baseUri, WebUtility.HtmlDecode(href.Trim()), out var url)) continue;
            var path = url.AbsolutePath.ToLowerInvariant();
            if (path.EndsWith(".svg", StringComparison.Ordinal) || Attr(attrs, "type")?.Contains("svg") == true) continue;
            var rank = rel.Contains("apple-touch-icon") ? 0 : path.EndsWith(".png", StringComparison.Ordinal) ? 1 : 2;
            found.Add((url, rank));
        }
        return [.. found.OrderBy(f => f.Rank).Select(f => f.Url)];
    }

    private static async Task<(string Html, Uri BaseUri)> GetHtmlAsync(HttpClient http, Uri page, CancellationToken ct)
    {
        using var resp = await http.GetAsync(page, HttpCompletionOption.ResponseHeadersRead, ct);
        var finalUri = resp.RequestMessage?.RequestUri ?? page;
        if (!resp.IsSuccessStatusCode) return ("", finalUri);
        var bytes = await ReadLimitedAsync(resp, MaxHtmlBytes, truncate: true, ct);
        return (Encoding.UTF8.GetString(bytes), finalUri);
    }

    private static async Task<byte[]?> GetImageAsync(HttpClient http, Uri url, CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode) return null;
        var type = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
        if (type.Contains("svg") || type.StartsWith("text/", StringComparison.Ordinal)) return null;
        var data = await ReadLimitedAsync(resp, MaxImageBytes, truncate: false, ct);
        return data.Length > 0 && LooksLikeImage(data) ? data : null;
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage resp, int max, bool truncate, CancellationToken ct)
    {
        if (!truncate && resp.Content.Headers.ContentLength > max) throw new FaviconException("Das Bild ist zu groß.");
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + n > max)
            {
                if (truncate) { ms.Write(buffer, 0, (int)(max - ms.Length)); break; }
                throw new FaviconException("Das Bild ist zu groß.");
            }
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>Prüft die Signatur, damit keine HTML-Fehlerseiten als Bild durchgehen.</summary>
    public static bool LooksLikeImage(ReadOnlySpan<byte> d) =>
        d.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47])            // PNG
        || d.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x01, 0x00])         // ICO
        || d.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])               // JPEG
        || d.StartsWith("GIF8"u8)
        || d.StartsWith("BM"u8)
        || (d.Length > 12 && d.StartsWith("RIFF"u8) && d[8..12].SequenceEqual("WEBP"u8));

    private static bool IsCertificateProblem(HttpRequestException ex) =>
        ex.InnerException is AuthenticationException || ex.HttpRequestError == HttpRequestError.SecureConnectionError;

    private static string? Attr(string tag, string name)
    {
        var m = Regex.Match(tag, $@"\b{name}\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return !m.Success ? null : m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
    }

    [GeneratedRegex(@"<link\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkTag();
}
