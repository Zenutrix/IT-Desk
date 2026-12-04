using System.Diagnostics;
using ITDesk.Core;

namespace ITDesk.Protocols.Rdp;

/// <summary>
/// Startet RDP extern: Windows über mstsc (Zugangsdaten kurzzeitig im Windows-Anmeldeinformationsspeicher),
/// macOS/Linux über FreeRDP (Passwort per stdin, nicht in der Befehlszeile).
/// Gateway, Ton, Laufwerke, Drucker, Smartcard und Multi-Monitor gehen bei mstsc über eine kurzlebige .rdp-Datei
/// (ohne Passwort), bei FreeRDP über die passenden Schalter.
/// Eingebettetes RDP (IronRDP) siehe <see cref="RdpSession"/>; der externe Start bleibt pro Sitzung bzw. im Kontextmenü wählbar.
/// </summary>
public sealed class ExternalRdpLauncher : IConnectionLauncher
{
    /// <summary>So lange bleiben die Zugangsdaten für mstsc im Anmeldeinformationsspeicher (und die .rdp-Datei auf der Platte).</summary>
    public static readonly TimeSpan CredentialLifetime = TimeSpan.FromSeconds(45);

    public ConnectionType Type => ConnectionType.Rdp;

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default) =>
        LaunchAsync(entry, password, null, ct);

    /// <param name="hostOverride">Anderer Zielhost (z. B. Umleitung durch den Verbindungsbroker); null = Host der Sitzung.</param>
    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, string? hostOverride, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var host = hostOverride ?? entry.Host;
        var extras = RdpExtras.From(entry);
        if (!LaunchGuard.IsSafeHost(host)) return Task.FromResult(LaunchResult.Fail("Ungültiger oder fehlender Host."));
        if (!LaunchGuard.IsSafeUser(entry.Username) || !LaunchGuard.IsSafeUser(entry.Domain))
            return Task.FromResult(LaunchResult.Fail("Benutzername oder Domäne enthält ungültige Zeichen."));
        if (!LaunchGuard.IsValidPort(entry.Port)) return Task.FromResult(LaunchResult.Fail("Ungültiger Port."));
        if (extras.HasGateway && !LaunchGuard.IsSafeHost(extras.Gateway)) return Task.FromResult(LaunchResult.Fail("Ungültiges RD-Gateway."));
        if (!LaunchGuard.IsSafeUser(extras.GatewayUsername)) return Task.FromResult(LaunchResult.Fail("Gateway-Benutzer enthält ungültige Zeichen."));

        var target = entry.Port is { } p && p != 3389 ? $"{host}:{p}" : host!;
        var user = string.IsNullOrEmpty(entry.Domain) || string.IsNullOrEmpty(entry.Username) || entry.Username.Contains('\\') || entry.Username.Contains('@')
            ? entry.Username
            : $"{entry.Domain}\\{entry.Username}";

        return Task.FromResult(OperatingSystem.IsWindows()
            ? LaunchWindows(host!, target, user, password, extras)
            : LaunchFreeRdp(target, entry.Username, entry.Domain, password, extras));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static LaunchResult LaunchWindows(string host, string target, string? user, string? password, RdpExtras extras)
    {
        if (!string.IsNullOrEmpty(user) && !string.IsNullOrEmpty(password))
        {
            var credTarget = $"TERMSRV/{host}";
            if (!WindowsCredentials.Write(credTarget, user, password))
                return LaunchResult.Fail("Zugangsdaten konnten nicht an Windows übergeben werden.");
            _ = Task.Delay(CredentialLifetime).ContinueWith(_ => WindowsCredentials.Delete(credTarget), TaskScheduler.Default);
        }

        List<string> args;
        if (extras.NeedsRdpFile)
        {
            // mstsc kennt Gateway & Umleitungen nur aus .rdp-Dateien. Die Datei enthält kein Passwort und wird gleich wieder gelöscht.
            string file;
            try
            {
                var dir = Path.Combine(Path.GetTempPath(), "ITDesk");
                Directory.CreateDirectory(dir);
                file = Path.Combine(dir, $"{Guid.NewGuid():N}.rdp");
                File.WriteAllText(file, RdpFile.Build(target, user, extras), new System.Text.UnicodeEncoding(false, true));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return LaunchResult.Fail($"RDP-Datei konnte nicht angelegt werden: {ex.Message}");
            }
            _ = Task.Delay(CredentialLifetime).ContinueWith(_ =>
            {
                try { File.Delete(file); } catch (Exception) { /* best effort */ }
            }, TaskScheduler.Default);
            args = [file];
        }
        else
        {
            args = [$"/v:{target}"];
        }

        var proc = ProcessHelper.Start("mstsc.exe", args);
        return proc is null ? LaunchResult.Fail("mstsc konnte nicht gestartet werden.") : new LaunchResult(true, $"RDP-Verbindung zu {target} gestartet.");
    }

    private static LaunchResult LaunchFreeRdp(string target, string? user, string? domain, string? password, RdpExtras extras)
    {
        string? exe;
        int? major = null;
        if ((exe = ProcessHelper.FindOnPath("xfreerdp3")) is not null || (exe = ProcessHelper.FindOnPath("sdl-freerdp3")) is not null) major = 3;
        else exe = ProcessHelper.FindOnPath("xfreerdp") ?? ProcessHelper.FindOnPath("sdl-freerdp");
        if (exe is null) return LaunchResult.Fail("FreeRDP ist nicht installiert (xfreerdp3 / xfreerdp).");
        // Die Gateway-Schalter unterscheiden sich zwischen FreeRDP 2 und 3 – nur dann die Version abfragen.
        if (major is null && extras.HasGateway) major = ProbeMajorVersion(exe);

        var args = FreeRdpArguments.Build(target, user, domain, !string.IsNullOrEmpty(password), extras, major ?? 3);
        var proc = ProcessHelper.Start(exe, args, redirectStdin: !string.IsNullOrEmpty(password));
        if (proc is null) return LaunchResult.Fail("FreeRDP konnte nicht gestartet werden.");
        if (!string.IsNullOrEmpty(password))
        {
            proc.StandardInput.WriteLine(password);
            proc.StandardInput.Close();
        }
        return new LaunchResult(true, $"RDP-Verbindung zu {target} gestartet.");
    }

    private static int? ProbeMajorVersion(string exe)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            psi.ArgumentList.Add("--version");
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var output = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(); } catch (Exception) { /* egal */ }
                return null;
            }
            return FreeRdpArguments.ParseMajorVersion(output.Result);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
