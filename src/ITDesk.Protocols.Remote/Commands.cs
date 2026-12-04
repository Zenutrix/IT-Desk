using System.Globalization;
using ITDesk.Core;

namespace ITDesk.Protocols.Remote;

/// <summary>
/// Baut die Aufrufe der Kommandozeilen-Typen (ohne Ausführung, daher testbar). Programme stehen hier als logische Namen
/// („kubectl“, „ssms“); <see cref="ProgramLocator"/> findet sie beim Start.
/// Passwörter gehen nur über Umgebungsvariablen des Kindprozesses oder die Zwischenablage, nie in die Befehlszeile.
/// </summary>
public static class Commands
{
    /// <summary>Umgebungsvariable, über die PowerShell das Passwort einmalig liest (und danach löscht).</summary>
    public const string PowerShellSecretVariable = "ITDESK_SECRET";

    /// <summary>Befehl für eine Sitzung; <paramref name="error"/> bei ungültigen Eingaben.</summary>
    public static CommandSpec? For(Entry e, string? password, out string? error) => e.Type switch
    {
        ConnectionType.PowerShell => PowerShell(e, password, out error),
        ConnectionType.Mosh => Mosh(e, password, out error),
        ConnectionType.Container => Container(e, out error),
        ConnectionType.CloudShell => CloudShell(e, password, out error),
        ConnectionType.Database => Database(e, password, out error),
        ConnectionType.Ipmi => IpmiSol(e, password, out error),
        ConnectionType.VmConsole when VmPlatformOf(e) == "hyperv" => HyperV(e, out error),
        _ => Fail($"Für {ConnectionTypeInfo.DisplayName(e.Type)} gibt es keinen Befehl.", out error),
    };

    private static CommandSpec? Fail(string message, out string? error)
    {
        error = message;
        return null;
    }

    private static bool CheckHostUser(Entry e, out string? error)
    {
        error = !LaunchGuard.IsSafeHost(e.Host) ? "Ungültiger oder fehlender Host."
            : !LaunchGuard.IsSafeUser(e.Username) ? "Der Benutzername enthält ungültige Zeichen."
            : !LaunchGuard.IsSafeUser(e.Domain) ? "Die Domäne enthält ungültige Zeichen."
            : !LaunchGuard.IsValidPort(e.Port) ? "Ungültiger Port."
            : null;
        return error is null;
    }

    private static string Port(int port) => port.ToString(CultureInfo.InvariantCulture);

    /// <summary>Einfache Anführungszeichen für PowerShell-Zeichenketten.</summary>
    public static string PsQuote(string s) => "'" + s.Replace("'", "''") + "'";

    // ───────────── PowerShell Remoting (WinRM) ─────────────

    public static CommandSpec? PowerShell(Entry e, string? password, out string? error)
    {
        if (!CheckHostUser(e, out error)) return null;
        var ssl = e.GetBool(EntryOptions.PsUseSsl);
        var user = string.IsNullOrEmpty(e.Username) ? null : string.IsNullOrEmpty(e.Domain) ? e.Username : $"{e.Domain}\\{e.Username}";
        var script = new List<string>();
        var enter = $"Enter-PSSession -ComputerName {PsQuote(e.Host!)}";
        var defaultPort = ssl ? 5986 : 5985;
        if (e.Port is { } p && p != defaultPort) enter += $" -Port {Port(p)}";
        if (ssl) enter += " -UseSSL";
        var env = new Dictionary<string, string>();
        if (user is not null && !string.IsNullOrEmpty(password))
        {
            script.Add($"$itdeskPw = ConvertTo-SecureString $env:{PowerShellSecretVariable} -AsPlainText -Force");
            script.Add($"Remove-Item Env:{PowerShellSecretVariable}");
            script.Add($"$itdeskCred = [System.Management.Automation.PSCredential]::new({PsQuote(user)}, $itdeskPw)");
            script.Add("Remove-Variable itdeskPw");
            enter += " -Credential $itdeskCred";
            env[PowerShellSecretVariable] = password;
        }
        else if (user is not null)
        {
            enter += $" -Credential {PsQuote(user)}";
        }
        script.Add(enter);
        return new CommandSpec("pwsh", ["-NoLogo", "-NoExit", "-Command", string.Join("; ", script)], true,
            $"PowerShell-Remoting zu {e.Host}") { Environment = env.Count > 0 ? env : null };
    }

    // ───────────── Mosh ─────────────

    public static CommandSpec? Mosh(Entry e, string? password, out string? error)
    {
        if (!CheckHostUser(e, out error)) return null;
        var args = new List<string>();
        if (e.Port is { } p && p != 22) args.Add($"--ssh=ssh -p {Port(p)}");
        args.Add(string.IsNullOrEmpty(e.Username) ? e.Host! : $"{e.Username}@{e.Host}");
        return new CommandSpec("mosh", args, true, $"Mosh zu {e.Host}") { CopyPassword = !string.IsNullOrEmpty(password) };
    }

    // ───────────── Container ─────────────

    public static CommandSpec? Container(Entry e, out string? error)
    {
        error = null;
        var runtime = e.Get(EntryOptions.ContainerRuntime)?.ToLowerInvariant() ?? "docker";
        var target = e.Host?.Trim();
        var shell = e.Get(EntryOptions.ContainerShell) ?? "/bin/sh";
        var context = e.Get(EntryOptions.ContainerContext);
        var ns = e.Get(EntryOptions.ContainerNamespace);
        var container = e.Get(EntryOptions.ContainerName);
        if (!ArgGuard.IsSafeIdentifier(target)) return Fail("Ungültiger Container- bzw. Pod-Name.", out error);
        if (!ArgGuard.IsSafeShell(shell)) return Fail("Ungültige Shell (z. B. /bin/sh oder /bin/bash).", out error);
        if (context is not null && !ArgGuard.IsSafeIdentifier(context)) return Fail("Ungültiger Kontext.", out error);
        if (ns is not null && !ArgGuard.IsSafeIdentifier(ns)) return Fail("Ungültiger Namespace.", out error);
        if (container is not null && !ArgGuard.IsSafeIdentifier(container)) return Fail("Ungültiger Containername.", out error);

        if (runtime == "kubectl")
        {
            var args = new List<string>();
            if (context is not null) { args.Add("--context"); args.Add(context); }
            if (ns is not null) { args.Add("-n"); args.Add(ns); }
            args.AddRange(["exec", "-it", target!]);
            if (container is not null) { args.Add("-c"); args.Add(container); }
            args.AddRange(["--", shell]);
            return new CommandSpec("kubectl", args, true, $"kubectl exec {target}");
        }
        var dargs = new List<string>();
        if (context is not null) { dargs.Add("--context"); dargs.Add(context); }
        dargs.AddRange(["exec", "-it", target!, shell]);
        return new CommandSpec("docker", dargs, true, $"docker exec {target}");
    }

    // ───────────── Cloud (Azure Bastion / AWS SSM) ─────────────

    public static CommandSpec? CloudShell(Entry e, string? password, out string? error)
    {
        error = null;
        var target = e.Host?.Trim();
        var provider = e.Get(EntryOptions.CloudProvider)?.ToLowerInvariant() ?? "aws";
        if (provider == "azure")
        {
            var bastion = e.Get(EntryOptions.CloudBastion);
            var group = e.Get(EntryOptions.CloudResourceGroup);
            if (!ArgGuard.IsSafeIdentifier(target, 1000)) return Fail("Ungültige Ziel-Ressourcen-ID (/subscriptions/…/virtualMachines/…).", out error);
            if (!ArgGuard.IsSafeIdentifier(bastion)) return Fail("Bitte den Namen des Bastion-Hosts angeben.", out error);
            if (!ArgGuard.IsSafeIdentifier(group)) return Fail("Bitte die Ressourcengruppe des Bastion-Hosts angeben.", out error);
            if (!LaunchGuard.IsSafeUser(e.Username)) return Fail("Der Benutzername enthält ungültige Zeichen.", out error);
            List<string> args = ["network", "bastion", "ssh", "--name", bastion!, "--resource-group", group!, "--target-resource-id", target!];
            if (string.IsNullOrEmpty(e.Username)) args.AddRange(["--auth-type", "AAD"]);
            else args.AddRange(["--auth-type", "password", "--username", e.Username]);
            return new CommandSpec("az", args, true, $"Azure Bastion zu {target!.Split('/')[^1]}") { CopyPassword = !string.IsNullOrEmpty(password) };
        }
        var profile = e.Get(EntryOptions.CloudProfile);
        var region = e.Get(EntryOptions.CloudRegion);
        if (!ArgGuard.IsSafeIdentifier(target)) return Fail("Ungültige Instanz-ID (z. B. i-0123456789abcdef0).", out error);
        if (profile is not null && !ArgGuard.IsSafeIdentifier(profile)) return Fail("Ungültiges AWS-Profil.", out error);
        if (region is not null && !ArgGuard.IsSafeIdentifier(region)) return Fail("Ungültige Region.", out error);
        List<string> aargs = ["ssm", "start-session", "--target", target!];
        if (profile is not null) aargs.AddRange(["--profile", profile]);
        if (region is not null) aargs.AddRange(["--region", region]);
        return new CommandSpec("aws", aargs, true, $"AWS SSM zu {target}");
    }

    // ───────────── Datenbank ─────────────

    public static string DbEngineOf(Entry e) => e.Get(EntryOptions.DbEngine)?.ToLowerInvariant() switch
    {
        "postgresql" or "postgres" => "postgresql",
        "mysql" or "mariadb" => "mysql",
        _ => "sqlserver",
    };

    public static int DbDefaultPort(string engine) => engine switch { "postgresql" => 5432, "mysql" => 3306, _ => 1433 };

    public static string DbClientOf(Entry e)
    {
        var engine = DbEngineOf(e);
        var client = e.Get(EntryOptions.DbClient)?.ToLowerInvariant();
        string[] allowed = engine switch
        {
            "postgresql" => ["psql", "pgadmin", "dbeaver"],
            "mysql" => ["mysql", "dbeaver"],
            _ => ["ssms", "sqlcmd", "dbeaver"],
        };
        return client is not null && allowed.Contains(client) ? client : allowed[0];
    }

    public static CommandSpec? Database(Entry e, string? password, out string? error)
    {
        if (!CheckHostUser(e, out error)) return null;
        var db = e.Get(EntryOptions.DbName);
        if (db is not null && !ArgGuard.IsSafeName(db, 128)) return Fail("Ungültiger Datenbankname.", out error);
        var engine = DbEngineOf(e);
        var client = DbClientOf(e);
        var port = e.Port ?? DbDefaultPort(engine);
        var host = e.Host!;
        var user = e.Username;
        var hasPw = !string.IsNullOrEmpty(password);
        var desc = $"{client} → {host}";

        switch (client)
        {
            case "ssms":
            {
                var server = port == 1433 ? host : $"{host},{Port(port)}";
                List<string> args = ["-S", server];
                if (db is not null) args.AddRange(["-d", db]);
                if (user is not null) args.AddRange(["-U", user]);
                else args.Add("-E");
                return new CommandSpec("ssms", args, false, desc) { CopyPassword = hasPw && user is not null };
            }
            case "sqlcmd":
            {
                List<string> args = ["-S", port == 1433 ? host : $"{host},{Port(port)}"];
                if (db is not null) args.AddRange(["-d", db]);
                if (user is not null) args.AddRange(["-U", user]);
                else args.Add("-E");
                return new CommandSpec("sqlcmd", args, true, desc)
                { Environment = hasPw && user is not null ? new Dictionary<string, string> { ["SQLCMDPASSWORD"] = password! } : null };
            }
            case "psql":
            {
                List<string> args = ["-h", host, "-p", Port(port)];
                if (user is not null) args.AddRange(["-U", user]);
                if (db is not null) args.AddRange(["-d", db]);
                return new CommandSpec("psql", args, true, desc)
                { Environment = hasPw ? new Dictionary<string, string> { ["PGPASSWORD"] = password! } : null };
            }
            case "mysql":
            {
                List<string> args = ["-h", host, "-P", Port(port)];
                if (user is not null) args.Add($"--user={user}");
                if (db is not null) args.Add($"--database={db}");
                return new CommandSpec("mysql", args, true, desc)
                { Environment = hasPw ? new Dictionary<string, string> { ["MYSQL_PWD"] = password! } : null };
            }
            case "pgadmin":
                return new CommandSpec("pgadmin", [], false, desc) { CopyPassword = hasPw };
            default: // dbeaver
            {
                if ((db ?? "").Contains('|') || (user ?? "").Contains('|') || e.Name.Contains('|'))
                    return Fail("Name, Benutzer und Datenbank dürfen für DBeaver kein „|“ enthalten.", out error);
                var driver = engine switch { "postgresql" => "postgresql", "mysql" => "mysql", _ => "sqlserver" };
                var spec = $"driver={driver}|host={host}|port={Port(port)}|name={e.Name}|connect=true|openConsole=true";
                if (db is not null) spec += $"|database={db}";
                if (user is not null) spec += $"|user={user}";
                return new CommandSpec("dbeaver", ["-con", spec], false, desc) { CopyPassword = hasPw };
            }
        }
    }

    // ───────────── iDRAC / iLO / IPMI: Seriell über LAN ─────────────

    /// <summary><c>ipmitool -I lanplus -H host -U user -E sol activate</c>; das Passwort liest ipmitool aus IPMI_PASSWORD (-E).</summary>
    public static CommandSpec? IpmiSol(Entry e, string? password, out string? error)
    {
        var host = e.Host ?? (Uri.TryCreate(e.Url, UriKind.Absolute, out var u) ? u.Host : null);
        if (!LaunchGuard.IsSafeHost(host)) return Fail("Für Seriell über LAN (SOL) wird der Host bzw. die IP des Management-Controllers benötigt.", out error);
        if (!LaunchGuard.IsSafeUser(e.Username)) return Fail("Der Benutzername enthält ungültige Zeichen.", out error);
        error = null;
        List<string> args = ["-I", "lanplus", "-H", host!];
        if (e.Username is not null) args.AddRange(["-U", e.Username]);
        if (!string.IsNullOrEmpty(password)) args.Add("-E");
        args.AddRange(["sol", "activate"]);
        return new CommandSpec("ipmitool", args, true, $"SOL {host}")
        { Environment = string.IsNullOrEmpty(password) ? null : new Dictionary<string, string> { ["IPMI_PASSWORD"] = password } };
    }

    // ───────────── VM-Konsole ─────────────

    public static string VmPlatformOf(Entry e) => e.Get(EntryOptions.VmPlatform)?.ToLowerInvariant() switch
    {
        "hyperv" => "hyperv",
        "esxi" => "esxi",
        _ => "proxmox",
    };

    public static CommandSpec? HyperV(Entry e, out string? error)
    {
        var host = string.IsNullOrWhiteSpace(e.Host) ? "localhost" : e.Host.Trim();
        var vm = e.Get(EntryOptions.VmName);
        if (!LaunchGuard.IsSafeHost(host)) return Fail("Ungültiger Hyper-V-Host.", out error);
        if (!ArgGuard.IsSafeName(vm, 100)) return Fail("Bitte den Namen der VM angeben.", out error);
        error = null;
        return new CommandSpec("vmconnect", [host, vm!], false, $"Hyper-V: {vm} auf {host}");
    }

    /// <summary>Web-Konsole: eingetragene URL oder – für Proxmox mit Knoten und VM-ID – die noVNC-Konsole.</summary>
    public static Uri? VmConsoleUrl(Entry e)
    {
        if (!string.IsNullOrWhiteSpace(e.Url) && NormalizeWebUrl(e.Url) is { } explicitUrl) return explicitUrl;
        if (!LaunchGuard.IsSafeHost(e.Host)) return null;
        var host = e.Host!.Contains(':') && !e.Host.StartsWith('[') ? $"[{e.Host}]" : e.Host;
        if (VmPlatformOf(e) == "esxi") return new Uri($"https://{host}/ui/");
        var vmid = e.Get(EntryOptions.VmName);
        var node = e.Get(EntryOptions.VmNode);
        if (vmid is not null && vmid.All(char.IsAsciiDigit) && node is not null && ArgGuard.IsSafeIdentifier(node))
            return new Uri($"https://{host}:8006/?console=kvm&novnc=1&vmid={vmid}&node={Uri.EscapeDataString(node)}&resize=scale");
        return new Uri($"https://{host}:8006/");
    }

    /// <summary>http/https-Adresse (ohne Schema → https).</summary>
    public static Uri? NormalizeWebUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();
        if (!url.Contains("://", StringComparison.Ordinal)) url = "https://" + url;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri : null;
    }

    /// <summary>Weboberfläche einer Sitzung: URL, sonst https://Host (iDRAC/iLO, VM-Konsole).</summary>
    public static Uri? WebUrl(Entry e) => e.Type switch
    {
        ConnectionType.VmConsole => VmConsoleUrl(e),
        ConnectionType.Ipmi => NormalizeWebUrl(e.Url) ?? (LaunchGuard.IsSafeHost(e.Host) ? NormalizeWebUrl(e.Host) : null),
        _ => NormalizeWebUrl(e.Url),
    };
}
