using System.Buffers.Binary;
using Devolutions.IronRdp;
using ITDesk.Protocols.Rdp;

namespace ITDesk.Core.Tests;

/// <summary>RD-Gateway, Umleitungen, externer Rückfall, Kerberos/NTLM, Broker, Pause-Taste, HiDPI – ohne Server testbar.</summary>
public sealed class RdpExtrasTests
{
    private static Dictionary<string, string> ParseRdp(string text) =>
        text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(':', 3))
            .ToDictionary(p => p[0], p => p[1] + ":" + p[2]);

    // ───────────────────────────── .rdp-Datei (mstsc) ─────────────────────────────

    [Fact]
    public void Rdp_file_contains_gateway_with_shared_credentials()
    {
        var extras = new RdpExtras { Gateway = "gw.example.test:443" };
        var rdp = ParseRdp(RdpFile.Build("srv.example.test", "EXAMPLE\\admin", extras));
        Assert.Equal("s:srv.example.test", rdp["full address"]);
        Assert.Equal("s:EXAMPLE\\admin", rdp["username"]);
        Assert.Equal("s:gw.example.test:443", rdp["gatewayhostname"]);
        Assert.Equal("i:1", rdp["gatewayusagemethod"]);
        Assert.Equal("i:1", rdp["gatewayprofileusagemethod"]);
        Assert.Equal("i:1", rdp["promptcredentialonce"]);
        Assert.DoesNotContain("password", RdpFile.Build("srv.example.test", "EXAMPLE\\admin", extras), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rdp_file_with_own_gateway_user_prompts_separately()
    {
        var rdp = ParseRdp(RdpFile.Build("srv", null, new RdpExtras { Gateway = "gw", GatewayUsername = "EXAMPLE\\gwuser" }));
        Assert.Equal("i:0", rdp["promptcredentialonce"]);
        Assert.False(rdp.ContainsKey("username"));
    }

    [Fact]
    public void Rdp_file_without_gateway_has_no_gateway_lines()
    {
        var text = RdpFile.Build("srv:3390", "u", new RdpExtras { Drives = true });
        Assert.DoesNotContain("gateway", text, StringComparison.Ordinal);
        Assert.Equal("s:srv:3390", ParseRdp(text)["full address"]);
    }

    [Theory]
    [InlineData(RdpAudioMode.Local, "i:0")]
    [InlineData(RdpAudioMode.Remote, "i:1")]
    [InlineData(RdpAudioMode.Off, "i:2")]
    public void Rdp_file_audio_mode(RdpAudioMode mode, string expected) =>
        Assert.Equal(expected, ParseRdp(RdpFile.Build("srv", null, new RdpExtras { Audio = mode }))["audiomode"]);

    [Fact]
    public void Rdp_file_redirections()
    {
        var on = ParseRdp(RdpFile.Build("srv", null, new RdpExtras { Drives = true, Printers = true, SmartCards = true, MultiMonitor = true }));
        Assert.Equal("s:*", on["drivestoredirect"]);
        Assert.Equal("i:1", on["redirectprinters"]);
        Assert.Equal("i:1", on["redirectsmartcards"]);
        Assert.Equal("i:1", on["use multimon"]);
        var off = ParseRdp(RdpFile.Build("srv", null, new RdpExtras { Audio = RdpAudioMode.Off }));
        Assert.Equal("s:", off["drivestoredirect"]);
        Assert.Equal("i:0", off["redirectprinters"]);
        Assert.Equal("i:0", off["redirectsmartcards"]);
        Assert.Equal("i:0", off["use multimon"]);
    }

    [Fact]
    public void Rdp_file_only_when_needed()
    {
        Assert.False(RdpExtras.Default.NeedsRdpFile);
        Assert.False(new RdpExtras { SystemKeys = true }.NeedsRdpFile); // betrifft nur eingebettet
        Assert.True(new RdpExtras { Gateway = "gw" }.NeedsRdpFile);
        Assert.True(new RdpExtras { Audio = RdpAudioMode.Remote }.NeedsRdpFile);
        Assert.True(new RdpExtras { Printers = true }.NeedsRdpFile);
    }

    // ───────────────────────────── FreeRDP ─────────────────────────────

    [Fact]
    public void FreeRdp_v3_gateway_shared_credentials()
    {
        var args = FreeRdpArguments.Build("srv.example.test", "admin", "EXAMPLE", true, new RdpExtras { Gateway = "gw.example.test" }, 3);
        Assert.Equal(["/v:srv.example.test", "/dynamic-resolution", "/cert:tofu", "/u:admin", "/d:EXAMPLE", "/from-stdin", "/gateway:g:gw.example.test", "/sound"], args);
    }

    [Fact]
    public void FreeRdp_v3_gateway_own_user()
    {
        var args = FreeRdpArguments.Build("srv", null, null, false, new RdpExtras { Gateway = "gw:8443", GatewayUsername = "EXAMPLE\\gwuser" }, 3);
        Assert.Contains("/gateway:g:gw:8443,u:gwuser,d:EXAMPLE", args);
        Assert.DoesNotContain("/from-stdin", args);
    }

    [Fact]
    public void FreeRdp_v2_gateway_switches()
    {
        var args = FreeRdpArguments.Build("srv", "u", null, false, new RdpExtras { Gateway = "gw", GatewayUsername = "gwuser@example.test" }, 2);
        Assert.Contains("/g:gw", args);
        Assert.Contains("/gu:gwuser@example.test", args);
        Assert.DoesNotContain(args, a => a.StartsWith("/gd:", StringComparison.Ordinal));
        Assert.DoesNotContain(args, a => a.StartsWith("/gateway", StringComparison.Ordinal));
    }

    [Fact]
    public void FreeRdp_redirection_switches_and_audio()
    {
        var args = FreeRdpArguments.Build("srv", null, null, false,
            new RdpExtras { Audio = RdpAudioMode.Remote, Drives = true, Printers = true, SmartCards = true, MultiMonitor = true });
        Assert.Equal(["/v:srv", "/dynamic-resolution", "/cert:tofu", "/audio-mode:1", "/drives", "/printer", "/smartcard", "/multimon"], args);
        Assert.Contains("/audio-mode:2", FreeRdpArguments.Build("srv", null, null, false, new RdpExtras { Audio = RdpAudioMode.Off }));
        Assert.DoesNotContain(FreeRdpArguments.Build("srv", null, null, false, RdpExtras.Default), a => a.StartsWith("/g", StringComparison.Ordinal));
    }

    [Fact]
    public void FreeRdp_never_puts_password_on_command_line()
    {
        var args = FreeRdpArguments.Build("srv", "u", "d", true, new RdpExtras { Gateway = "gw", GatewayUsername = "x" });
        Assert.DoesNotContain(args, a => a.StartsWith("/p:", StringComparison.Ordinal) || a.StartsWith("/gp:", StringComparison.Ordinal) || a.Contains(",p:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("This is FreeRDP version 3.5.1 (3.5.1)", 3)]
    [InlineData("This is FreeRDP version 2.11.7 (n/a)", 2)]
    [InlineData("xfreerdp: unknown", null)]
    [InlineData("", null)]
    public void FreeRdp_version_parsing(string output, int? major) => Assert.Equal(major, FreeRdpArguments.ParseMajorVersion(output));

    // ───────────────────────────── Externer Rückfall ─────────────────────────────

    [Fact]
    public void External_policy()
    {
        Assert.Null(RdpExternalPolicy.ExternalReason(RdpExtras.Default, true));
        Assert.Null(RdpExternalPolicy.ExternalReason(new RdpExtras { Drives = true, SmartCards = true, Audio = RdpAudioMode.Remote, SystemKeys = true }, true));
        Assert.Equal("RD-Gateway", RdpExternalPolicy.ExternalReason(new RdpExtras { Gateway = "gw" }, true));
        Assert.Equal("Druckerumleitung, mehrere Monitore", RdpExternalPolicy.ExternalReason(new RdpExtras { Printers = true, MultiMonitor = true }, true));
        Assert.Equal("Laufwerksumleitung, Smartcard", RdpExternalPolicy.ExternalReason(new RdpExtras { Drives = true, SmartCards = true }, false));
    }

    [Fact]
    public void Extras_from_entry()
    {
        var e = new Entry
        {
            Type = ConnectionType.Rdp, RdpGateway = "  gw.example.test ", RdpGatewayUsername = " ", RdpAudio = RdpAudioMode.Off,
            RdpRedirectDrives = true, RdpRedirectPrinters = true, RdpRedirectSmartCards = true, RdpMultiMonitor = true, RdpSystemKeys = true,
        };
        var x = RdpExtras.From(e);
        Assert.Equal("gw.example.test", x.Gateway);
        Assert.Null(x.GatewayUsername);
        Assert.Equal(RdpAudioMode.Off, x.Audio);
        Assert.True(x.Drives && x.Printers && x.SmartCards && x.MultiMonitor && x.SystemKeys);
    }

    // ───────────────────────────── Kerberos / NTLM ─────────────────────────────

    [Theory]
    [InlineData("192.0.2.10", CredsspPackage.Ntlm)]
    [InlineData("[2001:db8::1]", CredsspPackage.Ntlm)]
    [InlineData("srv.example.test", CredsspPackage.Negotiate)]
    [InlineData("srv", CredsspPackage.Negotiate)]
    public void Preferred_package(string host, CredsspPackage expected) => Assert.Equal(expected, RdpHelpers.PreferredPackage(host));

    [Theory]
    [InlineData("KDC_ERR_PREAUTH_FAILED", false, true, false)]           // falsches Passwort über Kerberos
    [InlineData("STATUS_LOGON_FAILURE (0xC000006D)", false, false, false)]
    [InlineData("KDC_ERR_S_PRINCIPAL_UNKNOWN", false, true, true)]       // kein SPN für diesen Namen
    [InlineData("Kerberos error", false, false, true)]
    [InlineData("connection reset", false, true, true)]                  // Server lehnt Ticket ab
    [InlineData("connection reset", false, false, false)]
    [InlineData("anything", true, false, true)]                          // KDC nicht erreichbar
    public void Retry_with_ntlm(string detail, bool kdcFailed, bool kdcContacted, bool expected) =>
        Assert.Equal(expected, RdpHelpers.ShouldRetryWithNtlm(detail, kdcFailed, kdcContacted));

    [Theory]
    [InlineData("STATUS_NTLM_BLOCKED", true)]
    [InlineData("0xC0000418", true)]
    [InlineData("error 0xC000006E", true)]
    [InlineData("0x80090302", true)]
    [InlineData("0xC000006D", false)]
    public void Ntlm_rejected(string detail, bool expected) => Assert.Equal(expected, RdpHelpers.IsNtlmRejected(detail));

    // ───────────────────────────── Verbindungsbroker ─────────────────────────────

    [Fact]
    public void Redirect_target_prefers_resolvable_fqdn()
    {
        Assert.Equal("sh1.example.test", RdpHelpers.PickRedirectTarget("sh1.example.test\0", "192.0.2.21", "SH1", _ => true));
        Assert.Equal("192.0.2.21", RdpHelpers.PickRedirectTarget("sh1.example.test", "192.0.2.21", "SH1", _ => false));
        Assert.Equal("sh1.example.test", RdpHelpers.PickRedirectTarget("sh1.example.test", null, "SH1", _ => false));
        Assert.Equal("SH1", RdpHelpers.PickRedirectTarget("", "", "SH1"));
        Assert.Null(RdpHelpers.PickRedirectTarget(null, "", null));              // nur Routing-Token
        Assert.Null(RdpHelpers.PickRedirectTarget("bad host;rm", null, null));   // ungültige Zeichen
    }

    // ───────────────────────────── Tasten ─────────────────────────────

    [Fact]
    public void Pause_key_uses_e1_prefix()
    {
        // Kopf: 4 Ereignisse (4 << 2), Länge 10; dann Strg mit E1, NumLock, beide wieder los
        Assert.Equal(new byte[] { 0x10, 0x0A, 0x04, 0x1D, 0x00, 0x45, 0x05, 0x1D, 0x01, 0x45 }, RdpHelpers.EncodePause());
    }

    [Fact]
    public void Own_fastpath_encoding_matches_ironrdp()
    {
        byte[] Native(bool extended, byte code, bool pressed)
        {
            var db = InputDatabase.New();
            var sc = Scancode.FromU8(extended, code);
            if (!pressed) db.Apply(sc.AsOperationKeyPressed()).Encode().Dispose();
            using var vec = db.Apply(pressed ? sc.AsOperationKeyPressed() : sc.AsOperationKeyReleased()).Encode();
            var bytes = new byte[(int)vec.Size];
            vec.Fill(bytes);
            return bytes;
        }
        Assert.Equal(Native(false, 0x1E, true), RdpHelpers.EncodeFastPathKeys([(0x1E, 0)]));
        Assert.Equal(Native(true, 0x5B, true), RdpHelpers.EncodeFastPathKeys([(0x5B, RdpHelpers.KbdExtended)]));
        Assert.Equal(Native(true, 0x5B, false), RdpHelpers.EncodeFastPathKeys([(0x5B, RdpHelpers.KbdExtended | RdpHelpers.KbdRelease)]));
    }

    [Theory]
    [InlineData(0x5B, false, false, true)]   // Windows-Taste
    [InlineData(0x5C, false, false, true)]
    [InlineData(0x09, true, false, true)]    // Alt+Tab
    [InlineData(0x09, false, false, false)]  // Tab allein bleibt normal
    [InlineData(0x1B, false, true, true)]    // Strg+Esc
    [InlineData(0x1B, true, false, true)]    // Alt+Esc
    [InlineData(0x1B, false, false, false)]
    [InlineData(0x41, true, true, false)]    // A
    public void Keyboard_hook_captures_system_shortcuts(uint vk, bool alt, bool ctrl, bool expected) =>
        Assert.Equal(expected, RdpKeyboardHook.ShouldCapture(vk, alt, ctrl));

    // ───────────────────────────── HiDPI / Display Control ─────────────────────────────

    [Theory]
    [InlineData(1.0, 100)]
    [InlineData(1.25, 125)]
    [InlineData(1.5, 150)]
    [InlineData(2.0, 200)]
    [InlineData(0.5, 100)]
    [InlineData(6.0, 500)]
    [InlineData(double.NaN, 100)]
    public void Scale_percent(double scaling, int expected) => Assert.Equal(expected, RdpHelpers.ScalePercent(scaling));

    [Theory]
    [InlineData(100, 100u)]
    [InlineData(125, 100u)]
    [InlineData(150, 140u)]
    [InlineData(175, 180u)]
    [InlineData(300, 180u)]
    public void Device_scale_factor(int desktop, uint device) => Assert.Equal(device, RdpHelpers.DeviceScaleFactor(desktop));

    [Fact]
    public void Monitor_layout_pdu()
    {
        var pdu = RdpHelpers.EncodeMonitorLayout(2561, 1440, 150).AsSpan();
        Assert.Equal(56, pdu.Length);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(pdu));          // Typ MONITOR_LAYOUT
        Assert.Equal(56u, BinaryPrimitives.ReadUInt32LittleEndian(pdu[4..]));    // Länge
        Assert.Equal(40u, BinaryPrimitives.ReadUInt32LittleEndian(pdu[8..]));    // MonitorLayoutSize
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(pdu[12..]));    // ein Monitor
        var m = pdu[16..];
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(m));            // primär
        Assert.Equal(2560u, BinaryPrimitives.ReadUInt32LittleEndian(m[12..]));   // Breite gerade
        Assert.Equal(1440u, BinaryPrimitives.ReadUInt32LittleEndian(m[16..]));
        Assert.Equal(150u, BinaryPrimitives.ReadUInt32LittleEndian(m[32..]));    // DesktopScaleFactor
        Assert.Equal(140u, BinaryPrimitives.ReadUInt32LittleEndian(m[36..]));    // DeviceScaleFactor
    }

    [Fact]
    public void Display_control_caps_detection()
    {
        var caps = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(caps, 5);
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(4), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(8), 16);
        Assert.Equal(16u, RdpHelpers.ParseDisplayControlCaps(caps));
        Assert.Null(RdpHelpers.ParseDisplayControlCaps(RdpHelpers.EncodeMonitorLayout(800, 600, 100)));
        Assert.Null(RdpHelpers.ParseDisplayControlCaps([1, 2, 3]));
    }
}
