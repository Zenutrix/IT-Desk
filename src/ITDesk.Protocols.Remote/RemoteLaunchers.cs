using System.Diagnostics;
using ITDesk.Core;

namespace ITDesk.Protocols.Remote;

/// <summary>Sucht installierte Programme an den üblichen Orten (Programme-Ordner, /Applications, PATH).</summary>
internal static class Installed
{
    public static string? Find(IEnumerable<string> windows, IEnumerable<string> mac, IEnumerable<string> path)
    {
        if (OperatingSystem.IsWindows())
        {
            string?[] roots =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ];
            foreach (var rel in windows)
                foreach (var root in roots)
                    if (!string.IsNullOrEmpty(root) && File.Exists(Path.Combine(root, rel))) return Path.Combine(root, rel);
        }
        else if (OperatingSystem.IsMacOS())
        {
            foreach (var p in mac) if (File.Exists(p)) return p;
        }
        foreach (var name in path)
            if (ProcessHelper.FindOnPath(name) is { } found) return found;
        return null;
    }

    /// <summary>URI über das Betriebssystem öffnen (z. B. „anydesk:123456789“).</summary>
    public static bool OpenUri(string uri)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }) is not null;
            var opener = OperatingSystem.IsMacOS() ? "open" : "xdg-open";
            return ProcessHelper.Start(opener, [uri]) is not null;
        }
        catch (Exception) { return false; }
    }
}

/// <summary>
/// VNC über einen installierten Viewer (TigerVNC, RealVNC, TightVNC, UltraVNC); unter macOS die eingebaute Bildschirmfreigabe.
/// Das Passwort geht nie über die Befehlszeile (dort wäre es für andere Prozesse sichtbar) – es landet in der Zwischenablage.
/// </summary>
public sealed class VncLauncher : IConnectionLauncher
{
    public ConnectionType Type => ConnectionType.Vnc;

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host)) return Task.FromResult(LaunchResult.Fail("Ungültiger oder fehlender Host."));
        if (!LaunchGuard.IsValidPort(entry.Port)) return Task.FromResult(LaunchResult.Fail("Ungültiger Port."));
        var host = entry.Host!;
        var port = entry.Port ?? 5900;
        var copy = !string.IsNullOrEmpty(password);

        if (OperatingSystem.IsMacOS() && Find() is null)
        {
            var user = string.IsNullOrEmpty(entry.Username) || !LaunchGuard.IsSafeUser(entry.Username) ? "" : Uri.EscapeDataString(entry.Username) + "@";
            return Task.FromResult(Installed.OpenUri($"vnc://{user}{host}:{port}")
                ? new LaunchResult(true, $"VNC-Verbindung zu {host} gestartet (Bildschirmfreigabe).", copy)
                : LaunchResult.Fail("Die Bildschirmfreigabe konnte nicht gestartet werden."));
        }

        var exe = Find();
        if (exe is null)
            return Task.FromResult(LaunchResult.Fail("Kein VNC-Viewer gefunden – bitte TigerVNC, RealVNC, TightVNC oder UltraVNC installieren."));

        // „host::port“ verstehen alle gängigen Viewer als TCP-Port (einfacher Doppelpunkt wäre die Display-Nummer).
        var target = port == 5900 ? host : $"{host}::{port}";
        var proc = ProcessHelper.Start(exe, [target]);
        return Task.FromResult(proc is null
            ? LaunchResult.Fail("Der VNC-Viewer konnte nicht gestartet werden.")
            : new LaunchResult(true, copy ? $"VNC-Verbindung zu {target} gestartet – Passwort liegt in der Zwischenablage." : $"VNC-Verbindung zu {target} gestartet.", copy));
    }

    private static string? Find() => Installed.Find(
        [@"TigerVNC\vncviewer.exe", @"RealVNC\VNC Viewer\vncviewer.exe", @"TightVNC\tvnviewer.exe", @"uvnc bvba\UltraVNC\vncviewer.exe"],
        ["/Applications/VNC Viewer.app/Contents/MacOS/vncviewer", "/Applications/TigerVNC Viewer.app/Contents/MacOS/TigerVNC Viewer"],
        ["vncviewer", "xtigervncviewer", "tvnviewer"]);
}

/// <summary>TeamViewer über die Partner-ID. Das Passwort kommt in die Zwischenablage (TeamViewer akzeptiert es nur in der Befehlszeile).</summary>
public sealed class TeamViewerLauncher : IConnectionLauncher
{
    public ConnectionType Type => ConnectionType.TeamViewer;

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (RemoteId.Normalize(ConnectionType.TeamViewer, entry.Host) is not { } id)
            return Task.FromResult(LaunchResult.Fail("Ungültige TeamViewer-ID (9–10 Ziffern)."));
        var copy = !string.IsNullOrEmpty(password);
        var display = RemoteId.Display(id);

        var exe = Installed.Find(
            [@"TeamViewer\TeamViewer.exe"],
            ["/Applications/TeamViewer.app/Contents/MacOS/TeamViewer"],
            ["teamviewer"]);
        var ok = exe is not null
            ? ProcessHelper.Start(exe, ["-i", id]) is not null
            : Installed.OpenUri($"teamviewer10://control?device={id}");
        return Task.FromResult(ok
            ? new LaunchResult(true, copy ? $"TeamViewer-Verbindung zu {display} gestartet – Passwort liegt in der Zwischenablage." : $"TeamViewer-Verbindung zu {display} gestartet.", copy)
            : LaunchResult.Fail("TeamViewer ist nicht installiert."));
    }
}

/// <summary>AnyDesk über ID oder Alias. Das Passwort wird über stdin übergeben (--with-password), nicht über die Befehlszeile.</summary>
public sealed class AnyDeskLauncher : IConnectionLauncher
{
    public ConnectionType Type => ConnectionType.AnyDesk;

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (RemoteId.Normalize(ConnectionType.AnyDesk, entry.Host) is not { } id)
            return Task.FromResult(LaunchResult.Fail("Ungültige AnyDesk-ID (Ziffern oder Alias wie name@ad)."));
        var display = RemoteId.Display(id);

        var exe = Installed.Find(
            [@"AnyDesk\AnyDesk.exe"],
            ["/Applications/AnyDesk.app/Contents/MacOS/AnyDesk"],
            ["anydesk"]);
        if (exe is null)
        {
            return Task.FromResult(Installed.OpenUri($"anydesk:{id}")
                ? new LaunchResult(true, $"AnyDesk-Verbindung zu {display} gestartet.", !string.IsNullOrEmpty(password))
                : LaunchResult.Fail("AnyDesk ist nicht installiert."));
        }

        var withPassword = !string.IsNullOrEmpty(password);
        var proc = ProcessHelper.Start(exe, withPassword ? [id, "--with-password"] : [id], redirectStdin: withPassword);
        if (proc is null) return Task.FromResult(LaunchResult.Fail("AnyDesk konnte nicht gestartet werden."));
        if (withPassword)
        {
            try
            {
                proc.StandardInput.WriteLine(password);
                proc.StandardInput.Close();
            }
            catch (IOException) { /* AnyDesk hat stdin nicht gelesen – Passwort dann manuell */ }
        }
        return Task.FromResult(new LaunchResult(true, $"AnyDesk-Verbindung zu {display} gestartet."));
    }
}
