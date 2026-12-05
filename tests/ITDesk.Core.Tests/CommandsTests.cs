using ITDesk.Protocols.Remote;

namespace ITDesk.Core.Tests;

/// <summary>Befehle der Kommandozeilen-Typen: Argumente, keine Passwörter in der Befehlszeile, Schutz vor Argument-Injection.</summary>
public sealed class CommandsTests
{
    private static Entry E(ConnectionType t, string? host = "srv01", string? user = null, params (string Key, string Value)[] options)
    {
        var e = new Entry { Name = "Test", Type = t, Host = host, Username = user };
        foreach (var (k, v) in options) e.Set(k, v);
        return e;
    }

    private static CommandSpec Ok(Entry e, string? pw = null)
    {
        var spec = Commands.For(e, pw, out var error);
        Assert.Null(error);
        Assert.NotNull(spec);
        if (pw is not null) Assert.DoesNotContain(spec.Arguments, a => a.Contains(pw));
        return spec;
    }

    [Fact]
    public void PowerShell_passes_password_only_via_environment()
    {
        var e = E(ConnectionType.PowerShell, user: "admin");
        e.Domain = "beispiel";
        var spec = Ok(e, "Geh'eim");
        Assert.Equal("pwsh", spec.Program);
        Assert.Equal("Geh'eim", spec.Environment![Commands.PowerShellSecretVariable]);
        var script = spec.Arguments[^1];
        Assert.Contains("Enter-PSSession -ComputerName 'srv01'", script);
        Assert.Contains("'beispiel\\admin'", script);
        Assert.Contains("Remove-Item Env:ITDESK_SECRET", script);
        Assert.Contains("-NoExit", spec.Arguments);
    }

    [Fact]
    public void PowerShell_ssl_and_port()
    {
        var e = E(ConnectionType.PowerShell, options: (EntryOptions.PsUseSsl, "1"));
        Assert.EndsWith("-UseSSL", Ok(e).Arguments[^1]);
        e.Port = 6000;
        Assert.Contains("-Port 6000 -UseSSL", Ok(e).Arguments[^1]);
        Assert.Null(Ok(e).Environment);
    }

    [Fact]
    public void Ps_quote_escapes_single_quotes() => Assert.Equal("'a''b'", Commands.PsQuote("a'b"));

    [Theory]
    [InlineData("-oProxyCommand=calc")]
    [InlineData("srv; calc")]
    [InlineData("")]
    public void Bad_hosts_are_rejected(string host)
    {
        foreach (var t in new[] { ConnectionType.PowerShell, ConnectionType.Mosh, ConnectionType.Database })
        {
            Assert.Null(Commands.For(E(t, host), null, out var error));
            Assert.NotNull(error);
        }
    }

    [Fact]
    public void Mosh_with_port_and_user()
    {
        var e = E(ConnectionType.Mosh, user: "root");
        e.Port = 2222;
        var spec = Ok(e, "pw");
        Assert.Equal(["--ssh=ssh -p 2222", "root@srv01"], spec.Arguments);
        Assert.True(spec.CopyPassword);
    }

    [Fact]
    public void Docker_and_kubectl_exec()
    {
        Assert.Equal(["exec", "-it", "web", "/bin/sh"], Ok(E(ConnectionType.Container, "web")).Arguments);
        var k = Ok(E(ConnectionType.Container, "api-7d9f", options: [(EntryOptions.ContainerRuntime, "kubectl"), (EntryOptions.ContainerNamespace, "prod"),
            (EntryOptions.ContainerContext, "aks-1"), (EntryOptions.ContainerName, "app"), (EntryOptions.ContainerShell, "/bin/bash")]));
        Assert.Equal("kubectl", k.Program);
        Assert.Equal(["--context", "aks-1", "-n", "prod", "exec", "-it", "api-7d9f", "-c", "app", "--", "/bin/bash"], k.Arguments);
    }

    [Theory]
    [InlineData("web", "bash -c calc")]
    [InlineData("--privileged", "/bin/sh")]
    [InlineData("web x", "/bin/sh")]
    public void Container_injection_is_rejected(string target, string shell) =>
        Assert.Null(Commands.For(E(ConnectionType.Container, target, options: (EntryOptions.ContainerShell, shell)), null, out _));

    [Fact]
    public void Aws_ssm_and_azure_bastion()
    {
        var aws = Ok(E(ConnectionType.CloudShell, "i-0abc", options: [(EntryOptions.CloudProfile, "kunde"), (EntryOptions.CloudRegion, "eu-central-1")]));
        Assert.Equal(["ssm", "start-session", "--target", "i-0abc", "--profile", "kunde", "--region", "eu-central-1"], aws.Arguments);

        var vm = "/subscriptions/0000/resourceGroups/rg/providers/Microsoft.Compute/virtualMachines/vm1";
        var az = Ok(E(ConnectionType.CloudShell, vm, "azadmin", [(EntryOptions.CloudProvider, "azure"), (EntryOptions.CloudBastion, "bas"), (EntryOptions.CloudResourceGroup, "rg")]), "pw");
        Assert.Equal("az", az.Program);
        Assert.Contains("--target-resource-id", az.Arguments);
        Assert.Contains("password", az.Arguments);
        Assert.True(az.CopyPassword);
        Assert.Contains("vm1", az.Description);
    }

    [Fact]
    public void Database_clients_get_password_via_environment()
    {
        var pg = Ok(E(ConnectionType.Database, "db1", "app", [(EntryOptions.DbEngine, "postgresql"), (EntryOptions.DbName, "crm")]), "pw");
        Assert.Equal("psql", pg.Program);
        Assert.Equal(["-h", "db1", "-p", "5432", "-U", "app", "-d", "crm"], pg.Arguments);
        Assert.Equal("pw", pg.Environment!["PGPASSWORD"]);

        var my = Ok(E(ConnectionType.Database, "db1", "app", (EntryOptions.DbEngine, "mysql")), "pw");
        Assert.Equal("pw", my.Environment!["MYSQL_PWD"]);

        var ssms = Ok(E(ConnectionType.Database, "sql1", "sa"), "pw");
        Assert.Equal("ssms", ssms.Program);
        Assert.Equal(["-S", "sql1", "-U", "sa"], ssms.Arguments);
        Assert.True(ssms.CopyPassword);

        var win = Ok(E(ConnectionType.Database, "sql1", options: (EntryOptions.DbClient, "sqlcmd")));
        Assert.Contains("-E", win.Arguments);
    }

    [Fact]
    public void Database_client_must_fit_engine()
    {
        var e = E(ConnectionType.Database, "db", options: [(EntryOptions.DbEngine, "postgresql"), (EntryOptions.DbClient, "ssms")]);
        Assert.Equal("psql", Commands.DbClientOf(e));
    }

    [Fact]
    public void Dbeaver_connection_spec()
    {
        var spec = Ok(E(ConnectionType.Database, "db", "u", [(EntryOptions.DbEngine, "mysql"), (EntryOptions.DbClient, "dbeaver")]), "pw");
        Assert.Equal("-con", spec.Arguments[0]);
        Assert.Contains("driver=mysql|host=db|port=3306", spec.Arguments[1]);
        Assert.Null(Commands.For(E(ConnectionType.Database, "db", "u|x", (EntryOptions.DbClient, "dbeaver")), null, out _));
    }

    [Fact]
    public void Ipmi_sol_uses_environment_password()
    {
        var spec = Ok(E(ConnectionType.Ipmi, "10.0.0.50", "root"), "calvin");
        Assert.Equal(["-I", "lanplus", "-H", "10.0.0.50", "-U", "root", "-E", "sol", "activate"], spec.Arguments);
        Assert.Equal("calvin", spec.Environment!["IPMI_PASSWORD"]);

        var fromUrl = new Entry { Type = ConnectionType.Ipmi, Url = "https://idrac01.beispiel.local/login" };
        Assert.Equal("idrac01.beispiel.local", Ok(fromUrl).Arguments[3]);
    }

    [Fact]
    public void Hyperv_and_proxmox_console()
    {
        var hv = Ok(E(ConnectionType.VmConsole, "hv01", options: [(EntryOptions.VmPlatform, "hyperv"), (EntryOptions.VmName, "DC 01")]));
        Assert.Equal(["hv01", "DC 01"], hv.Arguments);

        var px = E(ConnectionType.VmConsole, "pve1", options: [(EntryOptions.VmName, "104"), (EntryOptions.VmNode, "pve1")]);
        Assert.Equal("https://pve1:8006/?console=kvm&novnc=1&vmid=104&node=pve1&resize=scale", Commands.WebUrl(px)!.AbsoluteUri);
        px.Url = "https://pve.beispiel.local:8006";
        Assert.Equal("pve.beispiel.local", Commands.WebUrl(px)!.Host);
        Assert.Equal("https://esx1/ui/", Commands.WebUrl(E(ConnectionType.VmConsole, "esx1", options: (EntryOptions.VmPlatform, "esxi")))!.AbsoluteUri);
        Assert.Equal("https://idrac1/", Commands.WebUrl(E(ConnectionType.Ipmi, "idrac1"))!.AbsoluteUri);
    }

    [Fact]
    public void Smb_unc_path()
    {
        Assert.Equal(@"\\fs01\daten\it", SmbLauncher.UncPath(E(ConnectionType.Smb, "fs01", options: (EntryOptions.SmbShare, "/daten/it/"))));
        Assert.Equal(@"\\fs01", SmbLauncher.UncPath(E(ConnectionType.Smb, "fs01")));
        Assert.Null(SmbLauncher.UncPath(E(ConnectionType.Smb, "fs01", options: (EntryOptions.SmbShare, @"..\c$"))));
        Assert.Null(SmbLauncher.UncPath(E(ConnectionType.Smb, "fs01", options: (EntryOptions.SmbShare, "a|b"))));
    }

    [Fact]
    public void Citrix_and_x2go_files_contain_no_password()
    {
        var e = E(ConnectionType.Citrix, "xa01", "anna", (EntryOptions.CitrixApp, "Outlook"));
        e.Domain = "beispiel";
        var ica = CitrixLauncher.IcaFile(e);
        Assert.Contains("Address=xa01:1494", ica);
        Assert.Contains("InitialProgram=#Outlook", ica);
        Assert.DoesNotContain("Password", ica);

        var x2 = X2GoLauncher.SessionFile(E(ConnectionType.X2Go, "lx1", "anna", (EntryOptions.X2GoCommand, "kde")));
        Assert.Contains("command=KDE", x2);
        Assert.Contains("host=lx1", x2);
        Assert.Contains("command=XFCE", X2GoLauncher.SessionFile(E(ConnectionType.X2Go, "lx1", options: (EntryOptions.X2GoCommand, "rm -rf"))));
    }

    [Fact]
    public void Vpn_commands()
    {
        Assert.Null(VpnConnector.For(E(ConnectionType.Rdp), out var none));
        Assert.Null(none);
        var e = E(ConnectionType.Rdp, options: [(EntryOptions.VpnKind, "rasdial"), (EntryOptions.VpnProfile, "Kunde A")]);
        var spec = VpnConnector.For(e, out var error);
        Assert.Null(error);
        if (OperatingSystem.IsWindows()) Assert.Equal(["Kunde A"], spec!.Arguments);
        Assert.Null(VpnConnector.For(E(ConnectionType.Rdp, options: [(EntryOptions.VpnKind, "openvpn"), (EntryOptions.VpnProfile, "-x")]), out error));
        Assert.NotNull(error);
    }

    // ---- WinBox (MikroTik) ----

    [Fact]
    public void WinBox_prefers_chosen_path_and_ignores_missing_one()
    {
        var file = Path.Combine(Path.GetTempPath(), $"WinBox-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(file, []);
        var before = WinBoxLauncher.ProgramPath;
        try
        {
            WinBoxLauncher.ProgramPath = file;
            Assert.Equal(file, WinBoxLauncher.Find());
            WinBoxLauncher.ProgramPath = file + ".fehlt";
            Assert.NotEqual(file + ".fehlt", WinBoxLauncher.Find());
        }
        finally
        {
            WinBoxLauncher.ProgramPath = before;
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("https://download.mikrotik.com/routeros/winbox/4.5/WinBox_Windows.zip", true)]
    [InlineData("http://download.mikrotik.com/routeros/winbox/4.5/WinBox_Windows.zip", false)]
    [InlineData("https://download.mikrotik.com.evil.example/WinBox_Windows.zip", false)]
    [InlineData("https://download.mikrotik.com/routeros/winbox/4.5/WinBox.dmg", false)]
    public void WinBox_installer_only_loads_mikrotik_zip(string url, bool allowed) =>
        Assert.Equal(allowed, WinBoxInstaller.IsAllowedUrl(url));

    [Fact]
    public void WinBox_installer_finds_executable_in_subfolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wb-{Guid.NewGuid():N}");
        var sub = Directory.CreateDirectory(Path.Combine(dir, "WinBox_Windows")).FullName;
        var name = OperatingSystem.IsWindows() ? "WinBox.exe" : "WinBox";
        File.WriteAllBytes(Path.Combine(sub, name), []);
        try { Assert.Equal(Path.Combine(sub, name), WinBoxInstaller.FindExecutable(dir)); }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void WinBox_download_is_official_mikrotik() =>
        Assert.StartsWith("https://download.mikrotik.com/routeros/winbox/", WinBoxLauncher.DownloadUrl);

    [Fact]
    public void WinBox_passes_address_user_and_password()
    {
        var e = E(ConnectionType.WinBox, "192.168.88.1", "admin");
        Assert.Equal(["192.168.88.1", "admin", "geheim"], WinBoxLauncher.BuildArguments(e, "geheim"));
    }

    [Fact]
    public void WinBox_appends_non_default_port_and_brackets_ipv6()
    {
        var e = E(ConnectionType.WinBox, "router.example", "admin");
        e.Port = 18291;
        Assert.Equal("router.example:18291", WinBoxLauncher.BuildArguments(e, null)[0]);
        e.Port = 8291;
        Assert.Equal("router.example", WinBoxLauncher.BuildArguments(e, null)[0]);
        var v6 = E(ConnectionType.WinBox, "fe80::1", "admin");
        v6.Port = 18291;
        Assert.Equal("[fe80::1]:18291", WinBoxLauncher.BuildArguments(v6, null)[0]);
    }

    [Fact]
    public void WinBox_mac_address_is_passed_without_port()
    {
        var e = E(ConnectionType.WinBox, "D4:CA:6D:01:02:03", "admin");
        e.Port = 18291;
        Assert.Equal("D4:CA:6D:01:02:03", WinBoxLauncher.BuildArguments(e, null)[0]);
    }

    [Fact]
    public void WinBox_without_user_passes_only_address()
    {
        Assert.Equal(["10.0.0.1"], WinBoxLauncher.BuildArguments(E(ConnectionType.WinBox, "10.0.0.1"), "pw"));
        Assert.Equal(["10.0.0.1", "admin", ""], WinBoxLauncher.BuildArguments(E(ConnectionType.WinBox, "10.0.0.1", "admin"), null));
    }

    [Fact]
    public void WinBox_defaults()
    {
        Assert.Equal("WinBox", ConnectionTypeInfo.DisplayName(ConnectionType.WinBox));
        Assert.Equal(8291, ConnectionTypeInfo.DefaultPort(ConnectionType.WinBox));
    }

    [Theory]
    [InlineData("a b", "'a b'")]
    [InlineData("it's", "'it'\\''s'")]
    [InlineData("user@host", "user@host")]
    public void Shell_quote(string input, string expected) => Assert.Equal(expected, ExternalTerminal.ShellQuote(input));
}
