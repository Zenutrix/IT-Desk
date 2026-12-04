using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Avalonia.Input;
using Devolutions.IronRdp;
using ITDesk.App.Controls;
using ITDesk.Protocols.Rdp;

namespace ITDesk.Core.Tests;

/// <summary>Alles rund um eingebettetes RDP, was ohne Server testbar ist.</summary>
public sealed class RdpTests
{
    // ───────────────────────────── Tastatur ─────────────────────────────

    [Theory]
    [InlineData(PhysicalKey.Escape, 0x01)]
    [InlineData(PhysicalKey.A, 0x1E)]
    [InlineData(PhysicalKey.Q, 0x10)]
    [InlineData(PhysicalKey.Z, 0x2C)] // physische Position: auf deutscher Tastatur „Y“
    [InlineData(PhysicalKey.Y, 0x15)] // physische Position: auf deutscher Tastatur „Z“
    [InlineData(PhysicalKey.Digit1, 0x02)]
    [InlineData(PhysicalKey.Digit0, 0x0B)]
    [InlineData(PhysicalKey.Enter, 0x1C)]
    [InlineData(PhysicalKey.Space, 0x39)]
    [InlineData(PhysicalKey.Backquote, 0x29)]   // ^
    [InlineData(PhysicalKey.IntlBackslash, 0x56)] // <>|
    [InlineData(PhysicalKey.F1, 0x3B)]
    [InlineData(PhysicalKey.F11, 0x57)]
    [InlineData(PhysicalKey.F12, 0x58)]
    [InlineData(PhysicalKey.NumPad7, 0x47)]
    [InlineData(PhysicalKey.NumPadMultiply, 0x37)]
    public void Basic_keys_map_to_set1_scancodes(PhysicalKey key, int code)
    {
        Assert.True(RdpKeyMap.TryGetScancode(key, out var sc));
        Assert.Equal(new RdpScancode((byte)code), sc);
    }

    [Theory]
    [InlineData(PhysicalKey.ArrowUp, 0x48)]
    [InlineData(PhysicalKey.ArrowLeft, 0x4B)]
    [InlineData(PhysicalKey.Home, 0x47)]
    [InlineData(PhysicalKey.Delete, 0x53)]
    [InlineData(PhysicalKey.ControlRight, 0x1D)]
    [InlineData(PhysicalKey.AltRight, 0x38)]   // AltGr
    [InlineData(PhysicalKey.MetaLeft, 0x5B)]
    [InlineData(PhysicalKey.ContextMenu, 0x5D)]
    [InlineData(PhysicalKey.NumPadEnter, 0x1C)]
    [InlineData(PhysicalKey.NumPadDivide, 0x35)]
    [InlineData(PhysicalKey.PrintScreen, 0x37)]
    public void Extended_keys_carry_e0_flag(PhysicalKey key, int code)
    {
        Assert.True(RdpKeyMap.TryGetScancode(key, out var sc));
        Assert.Equal(new RdpScancode((byte)code, Extended: true), sc);
    }

    [Fact]
    public void Numpad_and_navigation_block_differ_only_by_extended_flag()
    {
        RdpKeyMap.TryGetScancode(PhysicalKey.NumPad8, out var num);
        RdpKeyMap.TryGetScancode(PhysicalKey.ArrowUp, out var arrow);
        Assert.Equal(num.Code, arrow.Code);
        Assert.False(num.Extended);
        Assert.True(arrow.Extended);
    }

    [Fact]
    public void Every_scancode_is_used_by_one_key_only()
    {
        var duplicates = RdpKeyMap.All.GroupBy(kv => kv.Value).Where(g => g.Count() > 1)
            .Select(g => $"{g.Key}: {string.Join(", ", g.Select(kv => kv.Key))}").ToList();
        Assert.Empty(duplicates);
    }

    [Fact]
    public void All_letters_digits_and_function_keys_are_mapped()
    {
        for (var k = PhysicalKey.A; k <= PhysicalKey.Z; k++) Assert.True(RdpKeyMap.TryGetScancode(k, out _), k.ToString());
        for (var k = PhysicalKey.Digit0; k <= PhysicalKey.Digit9; k++) Assert.True(RdpKeyMap.TryGetScancode(k, out _), k.ToString());
        for (var k = PhysicalKey.F1; k <= PhysicalKey.F24; k++) Assert.True(RdpKeyMap.TryGetScancode(k, out _), k.ToString());
        Assert.False(RdpKeyMap.TryGetScancode(PhysicalKey.None, out _));
    }

    [Theory]
    [InlineData(PhysicalKey.Tab, KeyModifiers.Control, true)]
    [InlineData(PhysicalKey.Tab, KeyModifiers.Control | KeyModifiers.Shift, true)]
    [InlineData(PhysicalKey.Tab, KeyModifiers.None, false)]
    [InlineData(PhysicalKey.Tab, KeyModifiers.Alt, false)]                       // Alt+Tab gehört dem Server
    [InlineData(PhysicalKey.Tab, KeyModifiers.Control | KeyModifiers.Alt, false)]
    [InlineData(PhysicalKey.C, KeyModifiers.Control, false)]                     // Strg+C geht an den Server
    public void App_keeps_only_tab_switching(PhysicalKey key, KeyModifiers modifiers, bool expected) =>
        Assert.Equal(expected, RdpKeyMap.IsAppShortcut(key, modifiers));

    [Theory]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt, true)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift, true)]
    [InlineData(KeyModifiers.Control, false)]
    [InlineData(KeyModifiers.None, false)]
    public void Ctrl_alt_end_means_ctrl_alt_del(KeyModifiers modifiers, bool expected) =>
        Assert.Equal(expected, RdpKeyMap.IsCtrlAltDelShortcut(PhysicalKey.End, modifiers));

    [Fact]
    public void Scancode_text_shows_prefix()
    {
        Assert.Equal("1E", new RdpScancode(0x1E).ToString());
        Assert.Equal("E0 48", new RdpScancode(0x48, true).ToString());
    }

    // ───────────────────────────── Hilfsfunktionen ─────────────────────────────

    [Theory]
    [InlineData(1280, 800, 1280, 800)]
    [InlineData(1281, 799, 1280, 799)]     // Breite gerade
    [InlineData(50, 50, 200, 200)]         // Minimum
    [InlineData(10000, 9000, 8192, 8192)]  // Maximum
    [InlineData(-5, 0, 200, 200)]
    public void Desktop_size_is_normalized(int w, int h, int ew, int eh) =>
        Assert.Equal((ew, eh), RdpHelpers.NormalizeSize(w, h));

    [Theory]
    [InlineData("admin", null, "admin", null)]
    [InlineData(" admin ", " FIRMA ", "admin", "FIRMA")]
    [InlineData("FIRMA\\admin", null, "admin", "FIRMA")]
    [InlineData("FIRMA\\admin", "ANDERE", "admin", "ANDERE")] // ausdrückliche Domäne gewinnt
    [InlineData("admin@firma.example", null, "admin@firma.example", null)] // UPN bleibt
    [InlineData(".\\Administrator", null, "Administrator", ".")]          // lokales Konto
    [InlineData(null, "", "", null)]
    public void User_and_domain_are_split(string? user, string? domain, string expectedUser, string? expectedDomain) =>
        Assert.Equal((expectedUser, expectedDomain), RdpHelpers.SplitUser(user, domain));

    [Theory]
    [InlineData(1.0, 120)]
    [InlineData(-1.0, -120)]
    [InlineData(0.5, 60)]
    [InlineData(10.0, 255)]
    [InlineData(-10.0, -255)]
    [InlineData(0.0, 0)]
    public void Wheel_units(double delta, int expected) => Assert.Equal((short)expected, RdpHelpers.WheelUnits(delta));

    [Theory]
    [InlineData(0x04070407UL, 0x0407u)]   // Deutsch
    [InlineData(0x04070C07UL, 0x0407u)]   // Sprache Deutsch (Österreich), Layout Deutsch
    [InlineData(0x08070807UL, 0x0807u)]   // Deutsch (Schweiz)
    [InlineData(0xF0020409UL, 0x0409u)]   // Sonderlayout → Sprache
    public void Keyboard_layout_from_hkl(ulong hkl, uint expected) => Assert.Equal(expected, KeyboardLayout.FromHkl(hkl));

    [Fact]
    public void Keyboard_layout_from_empty_hkl_is_unknown() => Assert.Null(KeyboardLayout.FromHkl(0));

    [Theory]
    [InlineData("[2001:db8::1]", "2001:db8::1")]
    [InlineData(" server.example.test ", "server.example.test")]
    public void Host_is_unbracketed(string host, string expected) => Assert.Equal(expected, RdpHelpers.Unbracket(host));

    [Fact]
    public void Rect_union_and_clip()
    {
        var a = new RdpRect(10, 10, 19, 19);
        var b = new RdpRect(5, 15, 12, 30);
        Assert.Equal(new RdpRect(5, 10, 19, 30), a.Union(b));
        Assert.Equal(10, a.Width);
        Assert.Equal(new RdpRect(5, 15, 12, 24), b.Clip(100, 25));
        Assert.Null(new RdpRect(200, 0, 300, 10).Clip(100, 100));
        Assert.Equal(new RdpRect(0, 0, 99, 99), new RdpRect(-5, -5, 500, 500).Clip(100, 100));
    }

    // ───────────────────────────── Fehlertexte ─────────────────────────────

    [Theory]
    [InlineData(SocketError.HostNotFound, "Host nicht gefunden.")]
    [InlineData(SocketError.ConnectionRefused, "Verbindung abgelehnt")]
    [InlineData(SocketError.TimedOut, "Zeitüberschreitung")]
    public void Socket_errors_are_described_in_german(SocketError code, string expected)
    {
        var ex = RdpHelpers.Describe(new SocketException((int)code));
        Assert.Equal(RdpErrorKind.Network, ex.Kind);
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Connection_reset_during_login_means_wrong_credentials()
    {
        var reset = new IOException("reset", new SocketException((int)SocketError.ConnectionReset));
        Assert.Equal(RdpErrorKind.Network, RdpHelpers.Describe(reset).Kind);
        Assert.Equal(RdpErrorKind.Authentication, RdpHelpers.Describe(reset, duringAuth: true).Kind);
        var eof = new IronRdpLibException(IronRdpLibExceptionType.EndOfFile, "eof");
        Assert.Equal(RdpErrorKind.Authentication, RdpHelpers.Describe(eof, duringAuth: true).Kind);
        Assert.Contains("geschlossen", RdpHelpers.Describe(eof).Message);
    }

    [Fact]
    public void Other_exceptions_are_described()
    {
        Assert.Equal(RdpErrorKind.Canceled, RdpHelpers.Describe(new OperationCanceledException()).Kind);
        Assert.Equal(RdpErrorKind.Network, RdpHelpers.Describe(new TimeoutException()).Kind);
        Assert.Equal(RdpErrorKind.Network, RdpHelpers.Describe(new System.Security.Authentication.AuthenticationException()).Kind);
        Assert.Equal(RdpErrorKind.Network, RdpHelpers.Describe(new IronRdpLibException(IronRdpLibExceptionType.CannotResolveDns, "dns")).Kind);
        var own = new RdpConnectException(RdpErrorKind.CertificateRejected, "abgelehnt");
        Assert.Same(own, RdpHelpers.Describe(own));
        Assert.Same(own, RdpHelpers.Describe(new AggregateException(own)));
    }

    [Theory]
    [InlineData(IronRdpErrorKind.CredsspError, "server error 0xC000006D", false, RdpErrorKind.Authentication, "Passwort falsch")]
    [InlineData(IronRdpErrorKind.Generic, "STATUS_LOGON_FAILURE", false, RdpErrorKind.Authentication, "Passwort falsch")]
    [InlineData(IronRdpErrorKind.CredsspError, "something", true, RdpErrorKind.Authentication, "Passwort falsch")]
    [InlineData(IronRdpErrorKind.CredsspError, "0xC0000071", true, RdpErrorKind.Other, "abgelaufen")]
    [InlineData(IronRdpErrorKind.CredsspError, "0xc0000234", true, RdpErrorKind.Other, "gesperrt")]
    [InlineData(IronRdpErrorKind.AccessDenied, "denied", false, RdpErrorKind.Authentication, "Zugriff verweigert")]
    [InlineData(IronRdpErrorKind.DecodeError, "bad pdu", false, RdpErrorKind.Other, "RDP-Fehler: bad pdu")]
    public void Native_errors_are_described(IronRdpErrorKind kind, string detail, bool duringAuth, RdpErrorKind expectedKind, string expectedText)
    {
        var ex = RdpHelpers.DescribeNative(kind, detail, duringAuth);
        Assert.Equal(expectedKind, ex.Kind);
        Assert.Contains(expectedText, ex.Message);
    }

    // ───────────────────────────── Zertifikat ─────────────────────────────

    [Fact]
    public void Fingerprint_is_sha256_base64_without_padding()
    {
        var data = "IT-Desk"u8.ToArray();
        var expected = "SHA256:" + Convert.ToBase64String(SHA256.HashData(data)).TrimEnd('=');
        Assert.Equal(expected, RdpSession.Fingerprint(data));
        Assert.DoesNotContain("=", RdpSession.Fingerprint(data));
    }

    [Fact]
    public void Self_signed_certificate_is_described()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=rds.example.test", key, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

        var info = RdpSession.DescribeCertificate(cert, "rds.example.test", 3389, SslPolicyErrors.RemoteCertificateChainErrors);
        Assert.False(info.ChainValid);
        Assert.Equal("CN=rds.example.test", info.Subject);
        Assert.Equal(RdpSession.Fingerprint(cert.RawData), info.Fingerprint);
        Assert.Contains("selbstsigniert", info.Problem);

        var mismatch = RdpSession.DescribeCertificate(cert, "10.0.0.5", 3390, SslPolicyErrors.RemoteCertificateNameMismatch);
        Assert.Contains("Name passt nicht", mismatch.Problem);
        Assert.Equal(3390, mismatch.Port);

        var ok = RdpSession.DescribeCertificate(cert, "rds.example.test", 3389, SslPolicyErrors.None);
        Assert.True(ok.ChainValid);
        Assert.Null(ok.Problem);
    }
}
