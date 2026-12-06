using ITDesk.Data.Sqlite;
using Microsoft.Data.Sqlite;

namespace ITDesk.Core.Tests;

/// <summary>Format 2: OTP, SSH-Schlüssel, Hervorhebungsregeln, SSH-Optionen und Migration von Format 1.</summary>
public sealed class ItDeskFileV2Tests : IDisposable
{
    private const string Pw = "Test-Passwort-123";
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"itdesk-v2-{Guid.NewGuid():N}.itdesk");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _path, ItDeskFile.BackupPath(_path, 1) })
            if (File.Exists(f)) File.Delete(f);
    }

    [Fact]
    public async Task Older_app_is_locked_out_by_min_app_version()
    {
        await using (await ItDeskFile.CreateAsync(_path, Pw)) { }
        SqliteConnection.ClearAllPools();
        using (var db = new SqliteConnection($"Data Source={_path}"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE meta SET value = CAST('9.0.0' AS BLOB) WHERE key = 'min_app_version'";
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        SqliteConnection.ClearAllPools();

        var before = ItDeskFile.ClientVersion;
        try
        {
            ItDeskFile.ClientVersion = "0.1.0";
            var ex = await Assert.ThrowsAsync<ClientTooOldException>(() => ItDeskFile.OpenAsync(_path, Pw));
            Assert.Equal("9.0.0", ex.RequiredVersion);
            Assert.Contains("9.0.0", ex.Message);
        }
        finally
        {
            ItDeskFile.ClientVersion = before;
        }
    }

    [Fact]
    public async Task Beta_of_required_version_opens_file()
    {
        await using (await ItDeskFile.CreateAsync(_path, Pw)) { }
        SqliteConnection.ClearAllPools();
        var before = ItDeskFile.ClientVersion;
        try
        {
            ItDeskFile.ClientVersion = ItDeskFile.MinAppVersion + "-beta.1";
            await using var file = await ItDeskFile.OpenAsync(_path, Pw);
            Assert.NotNull(file);
        }
        finally
        {
            ItDeskFile.ClientVersion = before;
        }
    }

    [Fact]
    public async Task Otp_is_stored_separately_and_can_be_cleared()
    {
        var e = new Entry { Name = "VPN", Type = ConnectionType.Ssh, Host = "192.0.2.5" };
        await using (var file = await ItDeskFile.CreateAsync(_path, Pw))
            await file.SaveEntryAsync(e, PasswordChange.Keep, PasswordChange.Set("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP"));

        await using (var file = await ItDeskFile.OpenAsync(_path, Pw))
        {
            var loaded = Assert.Single(await file.GetEntriesAsync());
            Assert.True(loaded.HasOtp);
            Assert.Contains("JBSWY3DPEHPK3PXP", await file.GetOtpAsync(e.Id));

            await file.SaveEntryAsync(loaded, PasswordChange.Keep); // OTP bleibt
            Assert.NotNull(await file.GetOtpAsync(e.Id));
            await file.SaveEntryAsync(loaded, PasswordChange.Keep, PasswordChange.Clear);
            Assert.Null(await file.GetOtpAsync(e.Id));
            Assert.False(Assert.Single(await file.GetEntriesAsync()).HasOtp);
        }
        Assert.DoesNotContain("JBSWY3DPEHPK3PXP", System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(_path)));
    }

    [Fact]
    public async Task Ssh_options_roundtrip()
    {
        var jump = new Entry { Name = "Bastion", Type = ConnectionType.Ssh, Host = "192.0.2.1" };
        var e = new Entry
        {
            Name = "Switch", Type = ConnectionType.Ssh, Host = "10.0.0.2", JumpHostId = jump.Id, UseAgent = true,
            SshKeyId = Guid.NewGuid(), HighlightMode = HighlightMode.Set, HighlightSetId = Guid.NewGuid(),
            PortForwards =
            [
                new PortForward { ListenPort = 8443, TargetHost = "10.0.0.1", TargetPort = 443 },
                new PortForward { Kind = PortForwardKind.Dynamic, ListenPort = 1080 },
                new PortForward { ListenPort = 0 }, // ungültig → verworfen
            ],
        };
        await using (var file = await ItDeskFile.CreateAsync(_path, Pw))
        {
            await file.SaveEntryAsync(jump, PasswordChange.Keep);
            await file.SaveEntryAsync(e, PasswordChange.Keep);
        }
        await using (var file = await ItDeskFile.OpenAsync(_path, Pw))
        {
            var l = (await file.GetEntriesAsync()).Single(x => x.Name == "Switch");
            Assert.Equal(jump.Id, l.JumpHostId);
            Assert.True(l.UseAgent);
            Assert.Equal(e.SshKeyId, l.SshKeyId);
            Assert.Equal(HighlightMode.Set, l.HighlightMode);
            Assert.Equal(e.HighlightSetId, l.HighlightSetId);
            Assert.Equal(2, l.PortForwards.Count);
            Assert.Equal(PortForwardKind.Dynamic, l.PortForwards[1].Kind);
        }
    }

    [Fact]
    public async Task Rdp_external_option_roundtrip()
    {
        var external = new Entry { Name = "Terminalserver", Type = ConnectionType.Rdp, Host = "rds.example.test", RdpExternal = true };
        var embedded = new Entry { Name = "Fileserver", Type = ConnectionType.Rdp, Host = "fs.example.test" };
        var ssh = new Entry { Name = "Linux", Type = ConnectionType.Ssh, Host = "192.0.2.5", RdpExternal = true }; // gilt nur für RDP
        await using (var file = await ItDeskFile.CreateAsync(_path, Pw))
        {
            foreach (var e in new[] { external, embedded, ssh }) await file.SaveEntryAsync(e, PasswordChange.Keep);
        }
        await using (var file = await ItDeskFile.OpenAsync(_path, Pw))
        {
            var entries = await file.GetEntriesAsync();
            Assert.True(entries.Single(x => x.Name == "Terminalserver").RdpExternal);
            Assert.False(entries.Single(x => x.Name == "Fileserver").RdpExternal);
            Assert.False(entries.Single(x => x.Name == "Linux").RdpExternal);
        }
    }

    [Fact]
    public async Task Rdp_extras_roundtrip()
    {
        var rdp = new Entry
        {
            Name = "Gateway-Server", Type = ConnectionType.Rdp, Host = "rds.example.test",
            RdpGateway = "gw.example.test:443", RdpGatewayUsername = @"EXAMPLE\gw", RdpAudio = RdpAudioMode.Remote,
            RdpRedirectDrives = true, RdpRedirectPrinters = true, RdpRedirectSmartCards = true, RdpMultiMonitor = true, RdpSystemKeys = true,
        };
        var ssh = new Entry { Name = "Linux", Type = ConnectionType.Ssh, Host = "192.0.2.5", RdpGateway = "gw", RdpRedirectDrives = true }; // gilt nur für RDP
        await using (var file = await ItDeskFile.CreateAsync(_path, Pw))
        {
            await file.SaveEntryAsync(rdp, PasswordChange.Keep);
            await file.SaveEntryAsync(ssh, PasswordChange.Keep);
        }
        await using (var file = await ItDeskFile.OpenAsync(_path, Pw))
        {
            var entries = await file.GetEntriesAsync();
            var r = entries.Single(x => x.Name == "Gateway-Server");
            Assert.Equal("gw.example.test:443", r.RdpGateway);
            Assert.Equal(@"EXAMPLE\gw", r.RdpGatewayUsername);
            Assert.Equal(RdpAudioMode.Remote, r.RdpAudio);
            Assert.True(r.RdpRedirectDrives && r.RdpRedirectPrinters && r.RdpRedirectSmartCards && r.RdpMultiMonitor && r.RdpSystemKeys);
            var s = entries.Single(x => x.Name == "Linux");
            Assert.Null(s.RdpGateway);
            Assert.False(s.RdpRedirectDrives);
        }
    }

    [Fact]
    public async Task Ssh_keys_keep_secret_separate_and_secret_can_stay_unchanged()
    {
        var key = new SshKey { Name = "Netzwerk", KeyType = "ssh-ed25519", Fingerprint = "SHA256:abc", PublicKey = "ssh-ed25519 AAAA test" };
        await using var file = await ItDeskFile.CreateAsync(_path, Pw);
        await Assert.ThrowsAsync<ArgumentException>(() => file.SaveSshKeyAsync(new SshKey { Name = "ohne" }, null));

        await file.SaveSshKeyAsync(key, new SshKeySecret("-----BEGIN OPENSSH PRIVATE KEY-----\nGEHEIM\n", "pass"));
        key.Name = "Netzwerk (neu)";
        await file.SaveSshKeyAsync(key, null);

        var loaded = Assert.Single(await file.GetSshKeysAsync());
        Assert.Equal("Netzwerk (neu)", loaded.Name);
        Assert.True(loaded.HasPassphrase);
        var secret = await file.GetSshKeySecretAsync(key.Id);
        Assert.Equal("pass", secret!.Passphrase);
        Assert.Contains("GEHEIM", secret.PrivateKey);

        await file.DeleteSshKeyAsync(key.Id);
        Assert.Empty(await file.GetSshKeysAsync());
        Assert.Null(await file.GetSshKeySecretAsync(key.Id));
    }

    [Fact]
    public async Task Only_one_highlight_set_is_default_and_bad_rules_are_dropped()
    {
        await using var file = await ItDeskFile.CreateAsync(_path, Pw);
        var a = new HighlightSet { Name = "Cisco", IsDefault = true, Rules = [new() { Pattern = "down", Foreground = "#ff0000", Bold = true }, new() { Pattern = "" }] };
        var b = new HighlightSet { Name = "Linux", IsDefault = true, Rules = [new() { Pattern = "error", Foreground = "red; evil" }] };
        await file.SaveHighlightSetAsync(a);
        await file.SaveHighlightSetAsync(b);

        var sets = (await file.GetHighlightSetsAsync()).ToDictionary(s => s.Name);
        Assert.False(sets["Cisco"].IsDefault);
        Assert.True(sets["Linux"].IsDefault);
        var rule = Assert.Single(sets["Cisco"].Rules);
        Assert.Equal("#FF0000", rule.Foreground);
        Assert.Null(Assert.Single(sets["Linux"].Rules).Foreground);
        await Assert.ThrowsAsync<ArgumentException>(() => file.SaveHighlightSetAsync(new HighlightSet { Name = "p", IsPersonal = true }));
    }

    [Fact]
    public async Task Version1_file_is_migrated_with_backup_but_not_on_wrong_password()
    {
        var e = new Entry { Name = "Alt", Type = ConnectionType.Rdp, Host = "10.0.0.9" };
        await using (var file = await ItDeskFile.CreateAsync(_path, Pw))
            await file.SaveEntryAsync(e, PasswordChange.Set("pw"));
        Downgrade(_path);

        await Assert.ThrowsAsync<WrongPasswordException>(() => ItDeskFile.OpenAsync(_path, "falsch-falsch-falsch"));
        Assert.Equal(1, UserVersion(_path));
        Assert.False(File.Exists(ItDeskFile.BackupPath(_path, 1)));

        await using (var file = await ItDeskFile.OpenAsync(_path, Pw))
        {
            Assert.Equal("pw", await file.GetPasswordAsync(e.Id));
            await file.SaveEntryAsync(e, PasswordChange.Keep, PasswordChange.Set("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP"));
            Assert.Empty(await file.GetSshKeysAsync());
        }
        Assert.Equal(ItDeskFile.SchemaVersion, UserVersion(_path));
        Assert.True(File.Exists(ItDeskFile.BackupPath(_path, 1)));
        Assert.Equal(1, UserVersion(ItDeskFile.BackupPath(_path, 1)));
    }

    [Fact]
    public async Task Newer_file_is_rejected()
    {
        await using (var _ = await ItDeskFile.CreateAsync(_path, Pw)) { }
        Raw(_path, $"PRAGMA user_version = {ItDeskFile.SchemaVersion + 1};");
        var ex = await Assert.ThrowsAsync<InvalidDataSourceException>(() => ItDeskFile.OpenAsync(_path, Pw));
        Assert.Contains("neueren", ex.Message);
    }

    private static void Downgrade(string path) =>
        Raw(path, "DROP TABLE objects; ALTER TABLE entries DROP COLUMN otp; PRAGMA user_version = 1;");

    private static long UserVersion(string path)
    {
        using var db = new SqliteConnection($"Data Source={path};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        return (long)cmd.ExecuteScalar()!;
    }

    private static void Raw(string path, string sql)
    {
        using var db = new SqliteConnection($"Data Source={path};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
