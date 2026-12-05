using System.Diagnostics;
using System.Security.Cryptography;
using ITDesk.Crypto;
using ITDesk.Data.Common;
using ITDesk.Protocols.Ssh;
using ITDesk.Terminal;

namespace ITDesk.Core.Tests;

public class SshKeyImportTests
{
    [Fact]
    public void Imports_rsa_pem()
    {
        using var rsa = RSA.Create(2048);
        var details = SshKeyTools.Inspect(rsa.ExportRSAPrivateKeyPem(), null);
        Assert.Equal("ssh-rsa", details.KeyType);
        Assert.StartsWith("ssh-rsa AAAA", details.PublicKeyLine);
        Assert.False(SshKeyTools.IsEncrypted(rsa.ExportRSAPrivateKeyPem()));
    }

    [Fact]
    public void Imports_ecdsa_pem()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var details = SshKeyTools.Inspect(ec.ExportECPrivateKeyPem(), null);
        Assert.Equal("ecdsa-sha2-nistp256", details.KeyType);
    }

    [Fact]
    public void Imports_ed25519_openssh()
    {
        var pem = SshKeyTools.GenerateEd25519("test");
        Assert.False(SshKeyTools.IsEncrypted(pem));
        Assert.Equal("ssh-ed25519", SshKeyTools.Inspect(pem, null).KeyType);
    }

    [Fact]
    public void Detects_encrypted_formats()
    {
        Assert.True(SshKeyTools.IsEncrypted("-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: AES-128-CBC,00\n\nAAAA\n-----END RSA PRIVATE KEY-----"));
        Assert.True(SshKeyTools.IsEncrypted("-----BEGIN ENCRYPTED PRIVATE KEY-----\nAAAA\n-----END ENCRYPTED PRIVATE KEY-----"));
        Assert.True(SshKeyTools.IsEncrypted("PuTTY-User-Key-File-3: ssh-ed25519\nEncryption: aes256-cbc\nComment: x\n"));
        Assert.False(SshKeyTools.IsEncrypted("PuTTY-User-Key-File-3: ssh-ed25519\nEncryption: none\nComment: x\n"));
        Assert.False(SshKeyTools.IsEncrypted(""));
        Assert.False(SshKeyTools.IsEncrypted("-----BEGIN OPENSSH PRIVATE KEY-----\nkein base64!\n-----END OPENSSH PRIVATE KEY-----"));
    }

    /// <summary>Mit Passphrase geschützte Schlüssel aller Typen – erzeugt mit ssh-keygen (fehlt es, wird der Test übersprungen).</summary>
    [Theory]
    [InlineData("ed25519", "ssh-ed25519")]
    [InlineData("ecdsa", "ecdsa-sha2-nistp256")]
    [InlineData("rsa", "ssh-rsa")]
    public void Imports_passphrase_protected_openssh_keys(string type, string expected)
    {
        if (FindKeygen() is not { } keygen) return;
        var dir = Directory.CreateTempSubdirectory("itdesk-keytest-");
        try
        {
            var file = Path.Combine(dir.FullName, "key");
            const string passphrase = "test-passphrase-123";
            var args = new List<string> { "-q", "-t", type, "-N", passphrase, "-C", "test", "-f", file };
            if (type == "rsa") args.InsertRange(0, ["-b", "2048"]);
            var psi = new ProcessStartInfo(keygen) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using (var p = Process.Start(psi)!)
            {
                Assert.True(p.WaitForExit(60_000), "ssh-keygen hängt");
                Assert.True(p.ExitCode == 0, $"ssh-keygen: {p.StandardError.ReadToEnd()}");
            }

            var text = SshKeyTools.ReadKeyFile(file);
            Assert.True(SshKeyTools.IsEncrypted(text));
            Assert.Throws<SshKeyException>(() => SshKeyTools.Inspect(text, null));
            Assert.Throws<SshKeyException>(() => SshKeyTools.Inspect(text, "falsch"));
            Assert.Equal(expected, SshKeyTools.Inspect(text, passphrase).KeyType);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Key_file_errors_are_readable()
    {
        Assert.Throws<SshKeyException>(() => SshKeyTools.ReadKeyFile(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        var tmp = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmp, "ssh-ed25519 AAAA nur öffentlich");
            var ex = Assert.Throws<SshKeyException>(() => SshKeyTools.ReadKeyFile(tmp));
            Assert.Contains("kein privater", ex.Message);
        }
        finally { File.Delete(tmp); }
    }

    private static string? FindKeygen()
    {
        var name = OperatingSystem.IsWindows() ? "ssh-keygen.exe" : "ssh-keygen";
        if (OperatingSystem.IsWindows())
        {
            var sys = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", name);
            if (File.Exists(sys)) return sys;
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var p = Path.Combine(dir, name);
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { /* ungültiger Eintrag */ }
        }
        return null;
    }
}

public class PortForwardSpecTests
{
    [Theory]
    [InlineData("-L 8080:intern.firma.local:80", PortForwardKind.Local, "127.0.0.1", 8080, "intern.firma.local", 80)]
    [InlineData("-L 0.0.0.0:8080:10.0.0.5:443", PortForwardKind.Local, "0.0.0.0", 8080, "10.0.0.5", 443)]
    [InlineData("-L *:8080:10.0.0.5:443", PortForwardKind.Local, "0.0.0.0", 8080, "10.0.0.5", 443)]
    [InlineData("-R 9000:localhost:22", PortForwardKind.Remote, "127.0.0.1", 9000, "localhost", 22)]
    [InlineData("-D 1080", PortForwardKind.Dynamic, "127.0.0.1", 1080, null, null)]
    [InlineData("-d localhost:1080", PortForwardKind.Dynamic, "127.0.0.1", 1080, null, null)]
    [InlineData("1080", PortForwardKind.Dynamic, "127.0.0.1", 1080, null, null)]
    [InlineData("3389:rdp-server:3389", PortForwardKind.Local, "127.0.0.1", 3389, "rdp-server", 3389)]
    [InlineData("-L [::1]:8080:[fd00::5]:80", PortForwardKind.Local, "::1", 8080, "fd00::5", 80)]
    public void Parses_openssh_syntax(string text, PortForwardKind kind, string bind, int port, string? target, int? targetPort)
    {
        Assert.True(PortForwardSpec.TryParse(text, out var f, out var err), err);
        Assert.Equal(kind, f!.Kind);
        Assert.Equal(bind, f.BindAddress);
        Assert.Equal(port, f.ListenPort);
        Assert.Equal(target, f.TargetHost);
        Assert.Equal(targetPort, f.TargetPort);

        // Hin und zurück
        Assert.True(PortForwardSpec.TryParse(PortForwardSpec.Format(f), out var again, out _));
        Assert.Equal(PortForwardSpec.Format(f), PortForwardSpec.Format(again!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-L 8080:host")]
    [InlineData("-L 70000:host:80")]
    [InlineData("-L 8080:host:0")]
    [InlineData("-L 8080:-oProxyCommand=x:80")]
    [InlineData("-D a:b:c")]
    [InlineData("-L [::1:8080:host:80")]
    [InlineData("-R 9000:ziel mit leerzeichen:22")]
    public void Rejects_invalid_specs(string text)
    {
        Assert.False(PortForwardSpec.TryParse(text, out var f, out var err));
        Assert.Null(f);
        Assert.False(string.IsNullOrEmpty(err));
    }

    [Fact]
    public void Validates_lists()
    {
        var a = new PortForward { ListenPort = 8080, TargetHost = "a", TargetPort = 80 };
        var b = new PortForward { ListenPort = 8080, TargetHost = "b", TargetPort = 81 };
        var remote = new PortForward { Kind = PortForwardKind.Remote, ListenPort = 8080, TargetHost = "c", TargetPort = 82 };
        Assert.Null(PortForwardSpec.ValidateAll([a, remote])); // -L und -R auf demselben Port stören sich nicht
        Assert.Contains("doppelt", PortForwardSpec.ValidateAll([a, b]));
        Assert.NotNull(PortForwardSpec.ValidateAll([new PortForward { ListenPort = 1 }]));
        Assert.NotNull(PortForwardSpec.ValidateAll([.. Enumerable.Range(1, 51).Select(i => new PortForward { Kind = PortForwardKind.Dynamic, ListenPort = 1000 + i })]));
    }
}

public class JumpChainTests
{
    private static Entry Ssh(string name, string host, params JumpHop[] hops) => new()
    {
        Name = name, Type = ConnectionType.Ssh, Host = host, Username = "admin",
        SshExtras = hops.Length == 0 ? null : new SshExtras { JumpHops = [.. hops] },
    };

    [Fact]
    public void Resolves_nested_chain_in_connect_order()
    {
        var bastion = Ssh("Bastion", "bastion.example.org");
        var dmz = Ssh("DMZ", "10.0.0.1", new JumpHop { EntryId = bastion.Id });
        var target = Ssh("Ziel", "10.1.0.5", new JumpHop { EntryId = dmz.Id }, new JumpHop { Target = "ops@172.16.0.1:2222" });
        var all = new[] { bastion, dmz, target }.ToDictionary(e => e.Id);

        var hops = JumpChain.Resolve(target, id => all.GetValueOrDefault(id), out var err);
        Assert.Null(err);
        Assert.NotNull(hops);
        Assert.Equal(["admin@bastion.example.org", "admin@10.0.0.1", "ops@172.16.0.1:2222"], hops.Select(h => h.ToString()).ToArray());
        Assert.Same(bastion, hops[0].Entry);
        Assert.Null(hops[2].Entry);
    }

    [Fact]
    public void Legacy_single_jump_host_still_works()
    {
        var jump = Ssh("Jump", "jump.example.org");
        var target = Ssh("Ziel", "10.1.0.5");
        target.JumpHostId = jump.Id;
        var hops = JumpChain.Resolve(target, id => id == jump.Id ? jump : null, out _);
        Assert.Single(hops!);
        Assert.Empty(JumpChain.Resolve(jump, _ => null, out _)!);
    }

    [Fact]
    public void Detects_cycles_missing_and_invalid_hops()
    {
        var a = Ssh("A", "a.example.org");
        var b = Ssh("B", "b.example.org", new JumpHop { EntryId = a.Id });
        a.SshExtras = new SshExtras { JumpHops = [new JumpHop { EntryId = b.Id }] };
        var all = new[] { a, b }.ToDictionary(e => e.Id);
        Assert.Null(JumpChain.Resolve(b, id => all.GetValueOrDefault(id), out var cycle));
        Assert.Contains("Kreis", cycle);

        var missing = Ssh("X", "x", new JumpHop { EntryId = Guid.NewGuid() });
        Assert.Null(JumpChain.Resolve(missing, _ => null, out var gone));
        Assert.Contains("existiert nicht", gone);

        var bad = Ssh("Y", "y", new JumpHop { Target = "-oProxyCommand=calc" });
        Assert.Null(JumpChain.Resolve(bad, _ => null, out var invalid));
        Assert.Contains("Ungültiger", invalid);

        var rdp = new Entry { Name = "RDP", Type = ConnectionType.Rdp, Host = "rdp" };
        var viaRdp = Ssh("Z", "z", new JumpHop { EntryId = rdp.Id });
        Assert.Null(JumpChain.Resolve(viaRdp, _ => rdp, out _));
    }

    [Fact]
    public void Limits_chain_length()
    {
        var hops = Enumerable.Range(1, JumpChain.MaxHops + 1).Select(i => new JumpHop { Target = $"h{i}.example.org" }).ToArray();
        Assert.Null(JumpChain.Resolve(Ssh("lang", "ziel", hops), _ => null, out var err));
        Assert.Contains("Zu viele", err);
    }

    [Fact]
    public void Nested_connect_options_unfold_outermost_first()
    {
        var first = new SshConnectOptions("erster", 22, "u", null);
        var second = new SshConnectOptions("zweiter", 22, "u", null) { Jump = first };
        var target = new SshConnectOptions("ziel", 22, "u", null) { Jump = second };
        Assert.Equal(["erster", "zweiter"], SshConnectionBase.JumpChainOf(target).Select(o => o.Host).ToArray());
        Assert.Empty(SshConnectionBase.JumpChainOf(first));
    }
}

public class TerminalProfileTests
{
    [Fact]
    public void Merge_prefers_session_values_and_sanitizes()
    {
        var global = new TerminalProfile { FontFamily = "Consolas", FontSize = 14, Theme = "itdesk", CursorStyle = "Block", CursorBlink = true, Scrollback = 5000, Bell = "Visual" };
        var over = new TerminalProfile { Theme = "nord", FontSize = 99, CursorStyle = "bar", Scrollback = 10, Bell = "Unsinn" };
        var m = TerminalProfile.Merge(global, over);
        Assert.Equal("Consolas", m.FontFamily);
        Assert.Equal(32, m.FontSize);
        Assert.Equal("nord", m.Theme);
        Assert.Equal("Bar", m.CursorStyle);
        Assert.True(m.CursorBlink);
        Assert.Equal(TerminalProfile.MinScrollback, m.Scrollback);
        Assert.Equal("Visual", m.Bell);

        var defaults = TerminalProfile.Merge(new TerminalProfile(), null);
        Assert.False(defaults.IsEmpty);
        Assert.Equal("itdesk", defaults.Theme);
        Assert.True(new TerminalProfile().IsEmpty);
    }

    [Fact]
    public void Themes_have_unique_keys_and_light_and_dark_variants()
    {
        var keys = TerminalThemes.All.Select(t => t.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.True(TerminalThemes.All.Count(t => t.IsLight) >= 3);
        Assert.True(TerminalThemes.All.Count(t => !t.IsLight) >= 5);
        Assert.Equal("itdesk", TerminalThemes.Find("gibt-es-nicht").Key);
        Assert.Equal("nord", TerminalThemes.Find("nord").Key);
    }

    [Fact]
    public void Black_theme_is_dark_with_black_background_and_blue_accent()
    {
        var black = TerminalThemes.Find("itdesk-black");
        Assert.Equal("itdesk-black", black.Key);
        Assert.Equal("IT-Desk Schwarz", black.Name);
        Assert.False(black.IsLight);
        Assert.Equal(0x000000u, black.Palette.Background);
        Assert.Equal(TerminalPalette.Default.Cursor, black.Palette.Cursor);
        Assert.Equal(TerminalPalette.Default.Selection, black.Palette.Selection);
    }

    [Fact]
    public void Session_extras_and_terminal_override_survive_encryption_roundtrip()
    {
        using var vault = Vault.CreateTeam();
        var codec = new RecordCodec(vault, "tester");
        var jumpId = Guid.NewGuid();
        var entry = new Entry
        {
            Name = "Server", Type = ConnectionType.Ssh, Host = "10.0.0.9",
            SshExtras = new SshExtras
            {
                KeyFilePath = "  ~/.ssh/id_ed25519  ",
                JumpHops = [new JumpHop { EntryId = jumpId }, new JumpHop { Target = "ops@bastion:2222" }, new JumpHop { Target = "  " }],
            },
            TerminalOverride = new TerminalProfile { Theme = "solarized-light", FontSize = 16, CursorStyle = "Underline", CursorBlink = false, Bell = "Off" },
        };
        entry.SshExtras.JumpHops.Add(new JumpHop { EntryId = entry.Id }); // Selbstverweis wird verworfen

        var back = codec.DecodeEntry(entry.Id, null, 1, DateTimeOffset.UtcNow, codec.EncodeEntry(entry), false, false);
        Assert.Equal("~/.ssh/id_ed25519", back.SshExtras!.KeyFilePath);
        Assert.Equal(2, back.SshExtras.JumpHops.Count);
        Assert.Equal(jumpId, back.SshExtras.JumpHops[0].EntryId);
        Assert.Equal("ops@bastion:2222", back.SshExtras.JumpHops[1].Target);
        Assert.Equal("solarized-light", back.TerminalOverride!.Theme);
        Assert.Equal(16, back.TerminalOverride.FontSize);
        Assert.False(back.TerminalOverride.CursorBlink);
        Assert.Equal("Off", back.TerminalOverride.Bell);
        Assert.Null(back.TerminalOverride.Scrollback);

        // Leere Angaben werden nicht gespeichert
        var plain = new Entry { Name = "Leer", Type = ConnectionType.Ssh, Host = "h", SshExtras = new SshExtras(), TerminalOverride = new TerminalProfile() };
        var plainBack = codec.DecodeEntry(plain.Id, null, 1, DateTimeOffset.UtcNow, codec.EncodeEntry(plain), false, false);
        Assert.Null(plainBack.SshExtras);
        Assert.Null(plainBack.TerminalOverride);

        // Clone ist tief
        var clone = entry.Clone();
        clone.SshExtras!.JumpHops.Clear();
        clone.TerminalOverride!.Theme = "nord";
        Assert.NotEmpty(entry.SshExtras.JumpHops);
        Assert.Equal("solarized-light", entry.TerminalOverride.Theme);
    }

    [Fact]
    public void Folder_highlight_survives_roundtrip()
    {
        using var vault = Vault.CreateTeam();
        var codec = new RecordCodec(vault, "tester");
        var setId = Guid.NewGuid();
        var folder = new Folder { Name = "Switches", HighlightMode = HighlightMode.Set, HighlightSetId = setId };
        var back = codec.DecodeFolder(folder.Id, null, 1, DateTimeOffset.UtcNow, codec.EncodeFolder(folder));
        Assert.Equal(HighlightMode.Set, back.HighlightMode);
        Assert.Equal(setId, back.HighlightSetId);

        var off = new Folder { Name = "Ruhig", HighlightMode = HighlightMode.Off, HighlightSetId = setId };
        var offBack = codec.DecodeFolder(off.Id, null, 1, DateTimeOffset.UtcNow, codec.EncodeFolder(off));
        Assert.Equal(HighlightMode.Off, offBack.HighlightMode);
        Assert.Null(offBack.HighlightSetId);
    }
}

public class TerminalCursorAndBellTests
{
    [Fact]
    public void Default_cursor_shape_applies_until_program_overrides()
    {
        var t = new TerminalEmulator(20, 5) { DefaultCursorShape = CursorShape.Bar };
        Assert.Equal(CursorShape.Bar, t.CursorShape);
        t.Feed("\e[4 q");
        Assert.Equal(CursorShape.Underline, t.CursorShape);
        t.DefaultCursorShape = CursorShape.Block; // Programm hat eigene Form – bleibt
        Assert.Equal(CursorShape.Underline, t.CursorShape);
        t.Feed("\e[0 q");
        Assert.Equal(CursorShape.Block, t.CursorShape);
    }

    [Fact]
    public void Bell_raises_event()
    {
        var t = new TerminalEmulator(20, 5);
        var count = 0;
        t.Bell += () => count++;
        t.Feed("a\ab\a");
        Assert.Equal(2, count);
    }
}
