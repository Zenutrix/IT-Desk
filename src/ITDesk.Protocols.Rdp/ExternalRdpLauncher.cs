using ITDesk.Core;

namespace ITDesk.Protocols.Rdp;

/// <summary>
/// Startet RDP extern: Windows über mstsc (Zugangsdaten kurzzeitig im Windows-Anmeldeinformationsspeicher),
/// macOS/Linux über FreeRDP (Passwort per stdin, nicht in der Befehlszeile).
/// Eingebettetes RDP (IronRDP) siehe <see cref="RdpSession"/>; der externe Start bleibt pro Sitzung bzw. im Kontextmenü wählbar.
/// </summary>
public sealed class ExternalRdpLauncher : IConnectionLauncher
{
    /// <summary>So lange bleiben die Zugangsdaten für mstsc im Anmeldeinformationsspeicher.</summary>
    public static readonly TimeSpan CredentialLifetime = TimeSpan.FromSeconds(45);

    public ConnectionType Type => ConnectionType.Rdp;

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host)) return Task.FromResult(LaunchResult.Fail("Ungültiger oder fehlender Host."));
        if (!LaunchGuard.IsSafeUser(entry.Username) || !LaunchGuard.IsSafeUser(entry.Domain))
            return Task.FromResult(LaunchResult.Fail("Benutzername oder Domäne enthält ungültige Zeichen."));
        if (!LaunchGuard.IsValidPort(entry.Port)) return Task.FromResult(LaunchResult.Fail("Ungültiger Port."));

        var host = entry.Host!;
        var target = entry.Port is { } p && p != 3389 ? $"{host}:{p}" : host;
        var user = string.IsNullOrEmpty(entry.Domain) || string.IsNullOrEmpty(entry.Username) || entry.Username.Contains('\\') || entry.Username.Contains('@')
            ? entry.Username
            : $"{entry.Domain}\\{entry.Username}";

        return Task.FromResult(OperatingSystem.IsWindows()
            ? LaunchWindows(host, target, user, password)
            : LaunchFreeRdp(target, entry.Username, entry.Domain, password));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static LaunchResult LaunchWindows(string host, string target, string? user, string? password)
    {
        if (!string.IsNullOrEmpty(user) && !string.IsNullOrEmpty(password))
        {
            var credTarget = $"TERMSRV/{host}";
            if (!WindowsCredentials.Write(credTarget, user, password))
                return LaunchResult.Fail("Zugangsdaten konnten nicht an Windows übergeben werden.");
            _ = Task.Delay(CredentialLifetime).ContinueWith(_ => WindowsCredentials.Delete(credTarget), TaskScheduler.Default);
        }

        var proc = ProcessHelper.Start("mstsc.exe", [$"/v:{target}"]);
        return proc is null ? LaunchResult.Fail("mstsc konnte nicht gestartet werden.") : new LaunchResult(true, $"RDP-Verbindung zu {target} gestartet.");
    }

    private static LaunchResult LaunchFreeRdp(string target, string? user, string? domain, string? password)
    {
        var exe = ProcessHelper.FindOnPath("xfreerdp3") ?? ProcessHelper.FindOnPath("xfreerdp") ?? ProcessHelper.FindOnPath("sdl-freerdp");
        if (exe is null) return LaunchResult.Fail("FreeRDP ist nicht installiert (xfreerdp3 / xfreerdp).");

        var args = new List<string> { $"/v:{target}", "/dynamic-resolution", "/cert:tofu" };
        if (!string.IsNullOrEmpty(user)) args.Add($"/u:{user}");
        if (!string.IsNullOrEmpty(domain)) args.Add($"/d:{domain}");
        if (!string.IsNullOrEmpty(password)) args.Add("/from-stdin");

        var proc = ProcessHelper.Start(exe, args, redirectStdin: !string.IsNullOrEmpty(password));
        if (proc is null) return LaunchResult.Fail("FreeRDP konnte nicht gestartet werden.");
        if (!string.IsNullOrEmpty(password))
        {
            proc.StandardInput.WriteLine(password);
            proc.StandardInput.Close();
        }
        return new LaunchResult(true, $"RDP-Verbindung zu {target} gestartet.");
    }
}
