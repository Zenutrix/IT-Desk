using ITDesk.Protocols.Web;

namespace ITDesk.Core.Tests;

public class FaviconFetcherTests
{
    private static readonly Uri Base = new("https://router.example/admin/index.html");

    [Fact]
    public void Finds_icons_and_prefers_larger_png_over_ico()
    {
        var html = """
            <html><head>
              <link rel="shortcut icon" href="/favicon.ico">
              <LINK REL='icon' type='image/png' href='img/logo-32.png'>
              <link rel="apple-touch-icon" href="https://cdn.example/touch.png" />
              <link rel="stylesheet" href="/style.css">
            </head></html>
            """;
        var links = FaviconFetcher.FindIconLinks(html, Base);
        Assert.Equal(
        [
            new Uri("https://cdn.example/touch.png"),
            new Uri("https://router.example/admin/img/logo-32.png"),
            new Uri("https://router.example/favicon.ico"),
        ], links);
    }

    [Fact]
    public void Skips_svg_and_mask_icons()
    {
        var html = """
            <link rel="icon" href="/icon.svg">
            <link rel="icon" type="image/svg+xml" href="/icon">
            <link rel="mask-icon" href="/mask.png">
            """;
        Assert.Empty(FaviconFetcher.FindIconLinks(html, Base));
    }

    [Theory]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A }, true)]
    [InlineData(new byte[] { 0x00, 0x00, 0x01, 0x00, 0x01, 0x00 }, true)]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, true)]
    [InlineData(new byte[] { 0x3C, 0x68, 0x74, 0x6D, 0x6C }, false)] // "<html"
    [InlineData(new byte[] { }, false)]
    public void Recognizes_image_signatures(byte[] data, bool expected) => Assert.Equal(expected, FaviconFetcher.LooksLikeImage(data));

    [Fact]
    public async Task Rejects_non_http_schemes()
    {
        var ex = await Assert.ThrowsAsync<FaviconException>(() => FaviconFetcher.FetchAsync(new Uri("file:///C:/Windows/win.ini"), false));
        Assert.Contains("http", ex.Message);
    }

    [Fact]
    public void Html_entities_in_href_are_decoded()
    {
        var links = FaviconFetcher.FindIconLinks("<link rel=icon href=\"/i.png?a=1&amp;b=2\">", Base);
        Assert.Equal("https://router.example/i.png?a=1&b=2", Assert.Single(links).AbsoluteUri);
    }
}
