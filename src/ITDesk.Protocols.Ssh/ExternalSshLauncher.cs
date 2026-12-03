using ITDesk.Core;

namespace ITDesk.Protocols.Ssh;

/// <summary>
/// Startet SSH im System-Terminal (Windows Terminal / cmd, macOS Terminal, Linux-Terminal).
/// OpenSSH nimmt kein Passwort über die Befehlszeile an – es wird daher in die Zwischenablage gelegt.
/// Standard ist das eingebettete Terminal (<see cref="SshSession"/>); dieser Weg ist die Alternative „In externem Terminal öffnen“.
/// </summary>
public sealed class ExternalSshLauncher : IConnectionLauncher
{
    public ConnectionType Type => ConnectionType.Ssh;

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host)) return Task.FromResult(LaunchResult.Fail("Ungültiger oder fehlender Host."));
        if (!LaunchGuard.IsSafeUser(entry.Username)) return Task.FromResult(LaunchResult.Fail("Benutzername enthält ungültige Zeichen."));
        if (!LaunchGuard.IsValidPort(entry.Port)) return Task.FromResult(LaunchResult.Fail("Ungültiger Port."));

        var sshArgs = new List<string>();
        if (entry.Port is { } p && p != 22) { sshArgs.Add("-p"); sshArgs.Add(p.ToString()); }
        sshArgs.Add(string.IsNullOrEmpty(entry.Username) ? entry.Host! : $"{entry.Username}@{entry.Host}");

        var started = OperatingSystem.IsWindows() ? StartWindows(entry.Name, sshArgs)
            : OperatingSystem.IsMacOS() ? StartMac(sshArgs)
            : StartLinux(sshArgs);

        if (!started) return Task.FromResult(LaunchResult.Fail("Es wurde kein Terminal bzw. kein ssh-Client gefunden."));
        var hasPw = !string.IsNullOrEmpty(password);
        return Task.FromResult(new LaunchResult(true,
            hasPw ? $"SSH zu {entry.Host} gestartet – Passwort liegt 30 s in der Zwischenablage." : $"SSH zu {entry.Host} gestartet.",
            CopyPasswordToClipboard: hasPw));
    }

    private static bool StartWindows(string title, List<string> sshArgs)
    {
        if (ProcessHelper.FindOnPath("wt") is { } wt)
            return ProcessHelper.Start(wt, ["new-tab", "--title", SafeTitle(title), "ssh", .. sshArgs]) is not null;
        if (ProcessHelper.FindOnPath("ssh") is { } ssh)
            return ProcessHelper.Start(ssh, sshArgs) is not null;
        return false;
    }

    private static bool StartMac(List<string> sshArgs)
    {
        // Werte sind durch LaunchGuard auf unkritische Zeichen beschränkt.
        var cmd = "ssh " + string.Join(' ', sshArgs);
        return ProcessHelper.Start("osascript", ["-e", $"tell application \"Terminal\" to do script \"{cmd}\"", "-e", "tell application \"Terminal\" to activate"]) is not null;
    }

    private static bool StartLinux(List<string> sshArgs)
    {
        foreach (var (term, prefix) in new[] { ("x-terminal-emulator", "-e"), ("gnome-terminal", "--"), ("konsole", "-e"), ("xterm", "-e") })
        {
            if (ProcessHelper.FindOnPath(term) is { } exe)
                return ProcessHelper.Start(exe, [prefix, "ssh", .. sshArgs]) is not null;
        }
        return false;
    }

    private static string SafeTitle(string title) => new(title.Where(c => !char.IsControl(c) && c != ';').Take(60).ToArray());
}
