using System.Diagnostics;
using ITDesk.Core;

namespace ITDesk.Protocols.Remote;

/// <summary>
/// „Vorher VPN verbinden“: startet vor der Sitzung ein VPN-Profil. Zugangsdaten kommen aus dem Profil selbst
/// (Windows-VPN mit gespeicherter Anmeldung, OpenVPN-GUI, WireGuard), nicht aus IT-Desk.
/// </summary>
public static class VpnConnector
{
    public static readonly string[] Kinds = ["rasdial", "wireguard", "openvpn"];

    public static string KindName(string kind) => kind switch
    {
        "rasdial" => "Windows-VPN (rasdial)",
        "wireguard" => "WireGuard",
        "openvpn" => "OpenVPN",
        _ => kind,
    };

    /// <summary>Befehl für das VPN der Sitzung; null, wenn keins eingestellt ist.</summary>
    public static CommandSpec? For(Entry e, out string? error)
    {
        error = null;
        var kind = e.Get(EntryOptions.VpnKind)?.ToLowerInvariant();
        var profile = e.Get(EntryOptions.VpnProfile);
        if (kind is null || !Kinds.Contains(kind)) return null;
        if (!ArgGuard.IsSafeName(profile, 260) || profile!.Contains('"'))
        {
            error = "Bitte das VPN-Profil (Name bzw. Konfigurationsdatei) angeben.";
            return null;
        }
        var desc = $"VPN „{profile}“";
        if (!OperatingSystem.IsWindows())
        {
            return OperatingSystem.IsMacOS()
                ? new CommandSpec("scutil", ["--nc", "start", profile], false, desc)
                : kind == "wireguard" ? new CommandSpec("wg-quick", ["up", profile], false, desc)
                : new CommandSpec("nmcli", ["connection", "up", profile], false, desc);
        }
        return kind switch
        {
            "rasdial" => new CommandSpec("rasdial", [profile], false, desc),
            "wireguard" => new CommandSpec("wireguard", ["/installtunnelservice", profile], false, desc),
            _ => new CommandSpec("openvpn-gui", ["--command", "connect", profile], false, desc),
        };
    }

    private static string? Locate(string program) => program switch
    {
        "rasdial" => Path.Combine(Environment.SystemDirectory, "rasdial.exe"),
        "wireguard" => Installed.Find([@"WireGuard\wireguard.exe"], [], ["wireguard"]),
        "openvpn-gui" => Installed.Find([@"OpenVPN\bin\openvpn-gui.exe"], [], ["openvpn-gui"]),
        _ => ProcessHelper.FindOnPath(program) ?? (File.Exists("/usr/sbin/" + program) ? "/usr/sbin/" + program : null),
    };

    /// <summary>VPN verbinden und auf das Ergebnis warten (höchstens 60 s). Erfolg auch, wenn es schon verbunden war.</summary>
    public static async Task<LaunchResult> ConnectAsync(CommandSpec spec, CancellationToken ct = default)
    {
        var exe = Locate(spec.Program);
        if (exe is null || !File.Exists(exe)) return LaunchResult.Fail($"{spec.Description}: {spec.Program} wurde nicht gefunden.");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in spec.Arguments) psi.ArgumentList.Add(a);
        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return LaunchResult.Fail($"{spec.Description} konnte nicht gestartet werden.");
            var stdout = proc.StandardOutput.ReadToEndAsync(ct);
            var stderr = proc.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try { await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return LaunchResult.Fail($"{spec.Description}: keine Antwort nach 60 s.");
            }
            // OpenVPN-GUI übergibt den Befehl an die laufende Instanz und kehrt sofort zurück – kurz Zeit zum Aufbauen geben.
            if (spec.Program == "openvpn-gui") await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            if (proc.ExitCode == 0) return new LaunchResult(true, $"{spec.Description} verbunden.");
            var output = ((await stderr.ConfigureAwait(false)).Trim() is { Length: > 0 } err ? err : (await stdout.ConfigureAwait(false)).Trim()).Split('\n').LastOrDefault()?.Trim();
            // WireGuard: Tunneldienst existiert bereits = schon verbunden.
            if (spec.Program == "wireguard" && output?.Contains("already", StringComparison.OrdinalIgnoreCase) == true) return new LaunchResult(true, $"{spec.Description} ist bereits verbunden.");
            return LaunchResult.Fail($"{spec.Description} fehlgeschlagen (Code {proc.ExitCode}){(string.IsNullOrEmpty(output) ? "" : $": {output}")}");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return LaunchResult.Fail($"{spec.Description}: {ex.Message}");
        }
    }
}
