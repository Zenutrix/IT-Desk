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

    /// <summary>Sitzung zu einer ID (für Jump-Hosts, die auf andere Sitzungen verweisen).</summary>
    public Func<Guid, Entry?>? Lookup { get; set; }

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host)) return Task.FromResult(LaunchResult.Fail("Ungültiger oder fehlender Host."));
        if (!LaunchGuard.IsSafeUser(entry.Username)) return Task.FromResult(LaunchResult.Fail("Benutzername enthält ungültige Zeichen."));
        if (!LaunchGuard.IsValidPort(entry.Port)) return Task.FromResult(LaunchResult.Fail("Ungültiger Port."));

        var hops = JumpChain.Resolve(entry, Lookup ?? (_ => null), out var hopError);
        if (hops is null) return Task.FromResult(LaunchResult.Fail(hopError ?? "Jump-Hosts lassen sich nicht auflösen."));
        var sshArgs = BuildArgs(entry, hops, out var error);
        if (error is not null) return Task.FromResult(LaunchResult.Fail(error));

        var started = OperatingSystem.IsWindows() ? StartWindows(entry.Name, sshArgs)
            : OperatingSystem.IsMacOS() ? StartMac(sshArgs)
            : StartLinux(sshArgs);

        if (!started) return Task.FromResult(LaunchResult.Fail("Es wurde kein Terminal bzw. kein ssh-Client gefunden."));
        var hasPw = !string.IsNullOrEmpty(password);
        var via = hops.Count > 0 ? $" über {hops.Count} Jump-Host{(hops.Count == 1 ? "" : "s")}" : "";
        return Task.FromResult(new LaunchResult(true,
            hasPw ? $"SSH zu {entry.Host}{via} gestartet – Passwort liegt 30 s in der Zwischenablage." : $"SSH zu {entry.Host}{via} gestartet.",
            CopyPasswordToClipboard: hasPw));
    }

    /// <summary>
    /// OpenSSH-Argumente: Port, Agent (-A), Schlüsseldatei (-i), Jump-Hosts (-J), Weiterleitungen (-L/-R/-D), Ziel.
    /// Jeder Wert wird geprüft, damit nichts als Option oder Befehl gedeutet werden kann. Bei Fehler leer mit Text in <paramref name="error"/>.
    /// </summary>
    public static List<string> BuildArgs(Entry entry, IReadOnlyList<ResolvedHop> hops, out string? error)
    {
        error = null;
        var args = new List<string>();
        if (entry.Port is { } p && p != 22) { args.Add("-p"); args.Add(p.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        if (entry.GetBool(EntryOptions.SshAgentForwarding)) args.Add("-A");

        if (entry.SshExtras?.KeyFilePath is { Length: > 0 } key)
        {
            if (!IsSafePath(key)) { error = "Der Pfad der Schlüsseldatei enthält ungültige Zeichen."; return []; }
            args.Add("-i");
            args.Add(key);
        }

        if (hops.Count > 0)
        {
            foreach (var h in hops)
            {
                if (!LaunchGuard.IsSafeHost(h.Host) || !LaunchGuard.IsSafeUser(h.Username) || !LaunchGuard.IsValidPort(h.Port))
                {
                    error = $"Ungültiger Jump-Host „{h}“.";
                    return [];
                }
            }
            args.Add("-J");
            args.Add(string.Join(',', hops.Select(h => h.ToString())));
        }

        foreach (var f in entry.PortForwards)
        {
            if (PortForwardSpec.Validate(f) is { } err) { error = $"Weiterleitung {f}: {err}"; return []; }
            var bind = Bracket(f.BindAddress.Trim());
            var listen = f.ListenPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            switch (f.Kind)
            {
                case PortForwardKind.Dynamic:
                    args.Add("-D"); args.Add($"{bind}:{listen}");
                    break;
                default:
                    args.Add(f.Kind == PortForwardKind.Remote ? "-R" : "-L");
                    args.Add($"{bind}:{listen}:{Bracket(f.TargetHost!.Trim())}:{f.TargetPort!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
                    break;
            }
        }

        args.Add(string.IsNullOrEmpty(entry.Username) ? entry.Host! : $"{entry.Username}@{entry.Host}");
        return args;
    }

    private static string Bracket(string host) => host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;

    // Pfade gehen über Windows Terminal („;“ trennt Befehle) bzw. AppleScript/Shell: Anführungszeichen, Steuerzeichen
    // und Shell-Sonderzeichen ausschließen; kein führendes '-'.
    private static bool IsSafePath(string path) =>
        path.Length <= 1024 && path[0] != '-' && !path.Any(c => char.IsControl(c) || c is '"' or '\'' or '`' or '$' or ';' or '|' or '&' or '<' or '>');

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
        // Jedes Argument in einfachen Anführungszeichen (Pfade mit Leerzeichen); die Werte enthalten keine Anführungszeichen
        // (LaunchGuard bzw. IsSafePath). Backslashes für den AppleScript-String verdoppeln.
        var cmd = "ssh " + string.Join(' ', sshArgs.Select(a => "'" + a + "'"));
        cmd = cmd.Replace("\\", "\\\\", StringComparison.Ordinal);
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
