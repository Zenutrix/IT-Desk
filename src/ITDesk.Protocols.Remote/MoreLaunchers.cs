using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using ITDesk.Core;

namespace ITDesk.Protocols.Remote;

/// <summary>Findet die externen Programme der Kommandozeilen-Typen (PATH und übliche Installationsorte).</summary>
public static class ProgramLocator
{
    public static string? Find(string name) => name switch
    {
        "pwsh" => ProcessHelper.FindOnPath("pwsh") ?? Installed.Find([@"PowerShell\7\pwsh.exe"], ["/usr/local/bin/pwsh"], ["powershell"]),
        "ssms" => Installed.Find(
            [@"Microsoft SQL Server Management Studio 21\Release\Common7\IDE\SSMS.exe", @"Microsoft SQL Server Management Studio 20\Common7\IDE\Ssms.exe",
             @"Microsoft SQL Server Management Studio 19\Common7\IDE\Ssms.exe", @"Microsoft SQL Server Management Studio 18\Common7\IDE\Ssms.exe"], [], ["ssms"]),
        "psql" => ProcessHelper.FindOnPath("psql") ?? FindVersioned("PostgreSQL", @"bin\psql.exe")
                  ?? FirstExisting("/Applications/Postgres.app/Contents/Versions/latest/bin/psql", "/opt/homebrew/bin/psql", "/usr/local/bin/psql"),
        "mysql" => ProcessHelper.FindOnPath("mysql") ?? FindVersioned("MySQL", @"bin\mysql.exe", "MySQL Server") ?? FindVersioned("MariaDB", @"bin\mysql.exe"),
        "pgadmin" => Installed.Find([@"pgAdmin 4\runtime\pgAdmin4.exe", @"Programs\pgAdmin 4\runtime\pgAdmin4.exe"],
            ["/Applications/pgAdmin 4.app/Contents/MacOS/pgAdmin 4"], ["pgadmin4"]),
        "dbeaver" => Installed.Find([@"DBeaver\dbeaver.exe", @"Programs\DBeaver\dbeaver.exe"], ["/Applications/DBeaver.app/Contents/MacOS/dbeaver"], ["dbeaver"]),
        "vmconnect" => OperatingSystem.IsWindows() ? FirstExisting(Path.Combine(Environment.SystemDirectory, "vmconnect.exe")) : null,
        "az" => OperatingSystem.IsWindows() ? FindOnPathWithExtension("az", ".cmd") ?? Installed.Find([@"Microsoft SDKs\Azure\CLI2\wbin\az.cmd"], [], []) : ProcessHelper.FindOnPath("az"),
        "aws" => ProcessHelper.FindOnPath("aws") ?? Installed.Find([@"Amazon\AWSCLIV2\aws.exe"], [], []),
        _ => ProcessHelper.FindOnPath(name),
    };

    /// <summary>Name zur Anzeige bei fehlendem Programm.</summary>
    public static string Product(string name) => name switch
    {
        "pwsh" => "PowerShell",
        "ssms" => "SQL Server Management Studio",
        "pgadmin" => "pgAdmin",
        "dbeaver" => "DBeaver",
        "vmconnect" => "Hyper-V-Verwaltungstools (vmconnect)",
        "az" => "Azure CLI (az)",
        "aws" => "AWS CLI mit Session-Manager-Plugin",
        "ipmitool" => "ipmitool",
        _ => name,
    };

    private static string? FirstExisting(params string[] paths) => paths.FirstOrDefault(File.Exists);

    private static string? FindOnPathWithExtension(string name, string ext)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim('"'), name + ext);
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { /* ungültiger PATH-Eintrag */ }
        }
        return null;
    }

    /// <summary>Versionierte Installationen, z. B. „C:\Program Files\PostgreSQL\17\bin\psql.exe“ (neueste zuerst).</summary>
    private static string? FindVersioned(string vendor, string relative, string? prefix = null)
    {
        if (!OperatingSystem.IsWindows()) return null;
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            var dir = Path.Combine(root, vendor);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(dir)) continue;
            try
            {
                foreach (var version in Directory.GetDirectories(dir).Where(d => prefix is null || Path.GetFileName(d).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                             .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var p = Path.Combine(version, relative);
                    if (File.Exists(p)) return p;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* nächster Ort */ }
        }
        return null;
    }

    /// <summary>Programm auflösen; null mit Hinweis, wenn es fehlt.</summary>
    public static CommandSpec? Resolve(CommandSpec spec, out string? error)
    {
        var exe = Find(spec.Program);
        error = exe is null ? $"{Product(spec.Program)} wurde nicht gefunden – bitte installieren bzw. in den PATH aufnehmen." : null;
        return exe is null ? null : spec with { Program = exe };
    }
}

/// <summary>Startet Kommandozeilen-Typen (PowerShell, Mosh, Datenbank, Container, Cloud, Hyper-V) in einem eigenen Fenster.</summary>
public sealed class CommandLauncher(ConnectionType type) : IConnectionLauncher
{
    public ConnectionType Type => type;

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (Commands.For(entry, password, out var error) is not { } spec) return Task.FromResult(LaunchResult.Fail(error!));
        return Task.FromResult(Start(spec, password));
    }

    public static LaunchResult Start(CommandSpec spec, string? password)
    {
        if (ProgramLocator.Resolve(spec, out var error) is not { } resolved) return LaunchResult.Fail(error!);
        if (!ExternalTerminal.Start(resolved, out var envPassed)) return LaunchResult.Fail($"{ProgramLocator.Product(spec.Program)} konnte nicht gestartet werden.");
        var copy = !string.IsNullOrEmpty(password) && (spec.CopyPassword || (spec.Environment is { Count: > 0 } && !envPassed));
        return new LaunchResult(true, copy ? $"{spec.Description} gestartet – Passwort liegt in der Zwischenablage." : $"{spec.Description} gestartet.", copy);
    }
}

/// <summary>Weboberflächen (VM-Konsole Proxmox/ESXi, iDRAC/iLO) im Standardbrowser; Hyper-V über vmconnect.</summary>
public sealed class WebConsoleLauncher(ConnectionType type) : IConnectionLauncher
{
    public ConnectionType Type => type;

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (type == ConnectionType.VmConsole && Commands.VmPlatformOf(entry) == "hyperv")
        {
            if (!OperatingSystem.IsWindows()) return Task.FromResult(LaunchResult.Fail("Hyper-V-Konsolen gibt es nur unter Windows."));
            return new CommandLauncher(type).LaunchAsync(entry, password, ct);
        }
        if (Commands.WebUrl(entry) is not { } uri) return Task.FromResult(LaunchResult.Fail("Ungültige oder fehlende Adresse (URL bzw. Host)."));
        return Task.FromResult(Installed.OpenUri(uri.AbsoluteUri)
            ? new LaunchResult(true, $"{uri.Host} im Browser geöffnet.", !string.IsNullOrEmpty(password))
            : LaunchResult.Fail("Der Browser konnte nicht geöffnet werden."));
    }
}

/// <summary>Windows-Freigabe (SMB): Verbindung mit Zugangsdaten herstellen und im Dateimanager öffnen.</summary>
public sealed partial class SmbLauncher : IConnectionLauncher
{
    public ConnectionType Type => ConnectionType.Smb;

    /// <summary>UNC-Pfad „\\host\freigabe“ (bzw. nur „\\host“).</summary>
    public static string? UncPath(Entry e)
    {
        if (!LaunchGuard.IsSafeHost(e.Host)) return null;
        var share = e.Get(EntryOptions.SmbShare)?.Trim().Trim('\\', '/').Replace('/', '\\');
        if (share is not null && (share.Contains("..", StringComparison.Ordinal) || share.Any(c => char.IsControl(c) || c is '"' or '<' or '>' or '|' or '*' or '?' or ':')))
            return null;
        return share is null ? $"\\\\{e.Host}" : $"\\\\{e.Host}\\{share}";
    }

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (UncPath(entry) is not { } unc) return Task.FromResult(LaunchResult.Fail("Ungültiger Host oder Freigabename."));
        if (!LaunchGuard.IsSafeUser(entry.Username) || !LaunchGuard.IsSafeUser(entry.Domain)) return Task.FromResult(LaunchResult.Fail("Benutzer oder Domäne enthalten ungültige Zeichen."));

        if (OperatingSystem.IsWindows())
        {
            string? note = null;
            if (entry.Username is not null)
            {
                var user = entry.Domain is null ? entry.Username : $"{entry.Domain}\\{entry.Username}";
                // Verbindung nur zur Freigabe selbst (\\host\share), Unterordner kann der Explorer danach öffnen.
                var root = string.Join('\\', unc.Split('\\').Take(4));
                var rc = Connect(root, user, password);
                note = rc switch
                {
                    0 or 85 or 1219 => null, // verbunden / schon verbunden / mit anderen Anmeldedaten verbunden
                    86 or 1326 => "Anmeldung abgelehnt – bitte Benutzer und Passwort prüfen.",
                    53 or 67 => "Freigabe nicht erreichbar.",
                    _ => $"Verbinden meldet Fehler {rc}.",
                };
            }
            if (note is not null && note.StartsWith("Anmeldung", StringComparison.Ordinal)) return Task.FromResult(LaunchResult.Fail(note));
            // Mit Unterpfad nur Ordner öffnen: Der Explorer würde eine Datei mit ihrem
            // Standardprogramm starten, und den Pfad kann jedes Team-Mitglied mit Schreibrecht setzen.
            if (unc.Split('\\').Length > 4) return OpenFolderAsync(unc, note);
            var ok = ProcessHelper.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), [unc]) is not null;
            return Task.FromResult(ok ? new LaunchResult(true, note ?? $"{unc} geöffnet.") : LaunchResult.Fail("Der Explorer konnte nicht gestartet werden."));
        }

        var share = entry.Get(EntryOptions.SmbShare)?.Trim('\\', '/').Replace('\\', '/');
        var user2 = entry.Username is null ? "" : Uri.EscapeDataString(entry.Domain is null ? entry.Username : $"{entry.Domain};{entry.Username}") + "@";
        // Abschließender „/“: Der Dateimanager behandelt das Ziel als Ordner und startet keine Datei.
        var url = $"smb://{user2}{entry.Host}/{(share is null ? "" : string.Join('/', share.Split('/').Select(Uri.EscapeDataString)) + "/")}";
        return Task.FromResult(Installed.OpenUri(url)
            ? new LaunchResult(true, $"{url} geöffnet.", !string.IsNullOrEmpty(password))
            : LaunchResult.Fail("Die Freigabe konnte nicht geöffnet werden."));
    }

    private static async Task<LaunchResult> OpenFolderAsync(string unc, string? note)
    {
        // Netzwerkzugriff nicht im UI-Thread.
        if (!await Task.Run(() => Directory.Exists(unc)).ConfigureAwait(false))
            return LaunchResult.Fail($"{unc} ist kein erreichbarer Ordner. SMB-Einträge öffnen nur Ordner, keine Dateien.");
        var ok = ProcessHelper.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), [unc + "\\"]) is not null;
        return ok ? new LaunchResult(true, note ?? $"{unc} geöffnet.") : LaunchResult.Fail("Der Explorer konnte nicht gestartet werden.");
    }

    [SupportedOSPlatform("windows")]
    private static unsafe int Connect(string remote, string user, string? password)
    {
        fixed (char* r = remote)
        {
            var resource = new NetResource { Type = 1 /* RESOURCETYPE_DISK */, RemoteName = r };
            return WNetAddConnection2W(&resource, password, user, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct NetResource
    {
        public int Scope, Type, DisplayType, Usage;
        public char* LocalName, RemoteName, Comment, Provider;
    }

    [LibraryImport("mpr.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int WNetAddConnection2W(NetResource* resource, string? password, string? user, int flags);
}

/// <summary>RustDesk über die ID. Das Passwort kommt in die Zwischenablage (nicht über die Befehlszeile).</summary>
public sealed class RustDeskLauncher : IConnectionLauncher
{
    public ConnectionType Type => ConnectionType.RustDesk;

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (RemoteId.Normalize(ConnectionType.RustDesk, entry.Host) is not { } id) return Task.FromResult(LaunchResult.Fail("Ungültige RustDesk-ID (9–10 Ziffern)."));
        var copy = !string.IsNullOrEmpty(password);
        var exe = Installed.Find([@"RustDesk\rustdesk.exe"], ["/Applications/RustDesk.app/Contents/MacOS/rustdesk"], ["rustdesk"]);
        var ok = exe is not null ? ProcessHelper.Start(exe, ["--connect", id]) is not null : Installed.OpenUri($"rustdesk://connection/new/{id}");
        return Task.FromResult(ok
            ? new LaunchResult(true, copy ? $"RustDesk-Verbindung zu {RemoteId.Display(id)} gestartet – Passwort liegt in der Zwischenablage." : $"RustDesk-Verbindung zu {RemoteId.Display(id)} gestartet.", copy)
            : LaunchResult.Fail("RustDesk ist nicht installiert."));
    }
}

/// <summary>Splashtop Business: kennt keinen dokumentierten Direktaufruf – App starten, Passwort bereitlegen.</summary>
public sealed class SplashtopLauncher : IConnectionLauncher
{
    public ConnectionType Type => ConnectionType.Splashtop;

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        var copy = !string.IsNullOrEmpty(password);
        var exe = Installed.Find([@"Splashtop\Splashtop Remote\Client for STB\strwinclt.exe", @"Splashtop\Splashtop Remote\Client for STP\strwinclt.exe"],
            ["/Applications/Splashtop Business.app/Contents/MacOS/Splashtop Business"], []);
        if (exe is null) return Task.FromResult(LaunchResult.Fail("Splashtop Business ist nicht installiert."));
        var ok = ProcessHelper.Start(exe, []) is not null;
        var target = string.IsNullOrWhiteSpace(entry.Host) ? "" : $" – Computer „{entry.Host}“ auswählen";
        return Task.FromResult(ok
            ? new LaunchResult(true, $"Splashtop gestartet{target}{(copy ? "; Passwort liegt in der Zwischenablage." : ".")}", copy)
            : LaunchResult.Fail("Splashtop konnte nicht gestartet werden."));
    }
}

/// <summary>Chrome Remote Desktop läuft im Browser; PIN bzw. Zugangscode kommt in die Zwischenablage.</summary>
public sealed class ChromeRemoteDesktopLauncher : IConnectionLauncher
{
    public ConnectionType Type => ConnectionType.ChromeRemoteDesktop;

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        var uri = Commands.NormalizeWebUrl(entry.Url) is { Host: "remotedesktop.google.com" } u ? u : new Uri("https://remotedesktop.google.com/access");
        var copy = !string.IsNullOrEmpty(password);
        return Task.FromResult(Installed.OpenUri(uri.AbsoluteUri)
            ? new LaunchResult(true, copy ? "Chrome Remote Desktop geöffnet – PIN liegt in der Zwischenablage." : "Chrome Remote Desktop geöffnet.", copy)
            : LaunchResult.Fail("Der Browser konnte nicht geöffnet werden."));
    }
}

/// <summary>X2Go: temporäre Sitzungsdatei erzeugen und an x2goclient übergeben.</summary>
public sealed class X2GoLauncher : IConnectionLauncher
{
    public ConnectionType Type => ConnectionType.X2Go;

    public static readonly string[] Desktops = ["XFCE", "KDE", "MATE", "LXDE", "LXQt", "GNOME", "CINNAMON", "UNITY", "TERMINAL"];

    public static string SessionFile(Entry e)
    {
        var cmd = e.Get(EntryOptions.X2GoCommand)?.ToUpperInvariant();
        if (cmd is null || !Desktops.Contains(cmd)) cmd = "XFCE";
        var sb = new StringBuilder();
        sb.AppendLine("[itdesk]");
        sb.AppendLine("name=IT-Desk");
        sb.AppendLine($"host={e.Host}");
        sb.AppendLine($"sshport={(e.Port ?? 22).ToString(CultureInfo.InvariantCulture)}");
        if (e.Username is not null) sb.AppendLine($"user={e.Username}");
        sb.AppendLine($"command={cmd}");
        sb.AppendLine("speed=2");
        sb.AppendLine("fullscreen=false");
        return sb.ToString();
    }

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host) || !LaunchGuard.IsSafeUser(entry.Username)) return Task.FromResult(LaunchResult.Fail("Ungültiger Host oder Benutzer."));
        var exe = Installed.Find([@"x2goclient\x2goclient.exe"], ["/Applications/x2goclient.app/Contents/MacOS/x2goclient"], ["x2goclient"]);
        if (exe is null) return Task.FromResult(LaunchResult.Fail("Der X2Go-Client ist nicht installiert."));
        var file = TempFile.Write("sessions", SessionFile(entry));
        var ok = ProcessHelper.Start(exe, [$"--session-conf={file}", "--session=IT-Desk", "--close-disconnect"]) is not null;
        var copy = !string.IsNullOrEmpty(password);
        return Task.FromResult(ok ? new LaunchResult(true, copy ? $"X2Go zu {entry.Host} gestartet – Passwort liegt in der Zwischenablage." : $"X2Go zu {entry.Host} gestartet.", copy)
            : LaunchResult.Fail("X2Go konnte nicht gestartet werden."));
    }
}

/// <summary>NoMachine über die nx://-Adresse (vom NoMachine-Client registriert).</summary>
public sealed class NoMachineLauncher : IConnectionLauncher
{
    public ConnectionType Type => ConnectionType.NoMachine;

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host) || !LaunchGuard.IsSafeUser(entry.Username)) return Task.FromResult(LaunchResult.Fail("Ungültiger Host oder Benutzer."));
        var user = entry.Username is null ? "" : Uri.EscapeDataString(entry.Username) + "@";
        var url = $"nx://{user}{entry.Host}:{(entry.Port ?? 4000).ToString(CultureInfo.InvariantCulture)}";
        var copy = !string.IsNullOrEmpty(password);
        return Task.FromResult(Installed.OpenUri(url)
            ? new LaunchResult(true, copy ? $"NoMachine zu {entry.Host} gestartet – Passwort liegt in der Zwischenablage." : $"NoMachine zu {entry.Host} gestartet.", copy)
            : LaunchResult.Fail("NoMachine ist nicht installiert."));
    }
}

/// <summary>
/// WinBox (MikroTik): „winbox.exe Adresse Benutzer Passwort“. WinBox kennt keinen anderen Weg zur automatischen
/// Anmeldung, das Passwort steht deshalb – anders als bei den übrigen Typen – auf der Befehlszeile des WinBox-Prozesses.
/// </summary>
public sealed class WinBoxLauncher : IConnectionLauncher
{
    private const int DefaultPort = 8291;

    public ConnectionType Type => ConnectionType.WinBox;

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host) || !LaunchGuard.IsSafeUser(entry.Username) || !LaunchGuard.IsValidPort(entry.Port))
            return Task.FromResult(LaunchResult.Fail("Ungültige Adresse, Benutzer oder Port."));
        var exe = Find();
        if (exe is null)
            return Task.FromResult(LaunchResult.Fail("WinBox wurde nicht gefunden. Wähle die WinBox-Datei aus oder lade WinBox bei MikroTik herunter."));
        var ok = StartProcess(entry, password) is not null;
        return Task.FromResult(ok ? new LaunchResult(true, $"WinBox zu {entry.Host} gestartet.") : LaunchResult.Fail("WinBox konnte nicht gestartet werden."));
    }

    /// <summary>WinBox-Prozess starten (für den Tab); null bei ungültigen Angaben oder fehlendem WinBox.</summary>
    public static System.Diagnostics.Process? StartProcess(Entry entry, string? password)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host) || !LaunchGuard.IsSafeUser(entry.Username) || !LaunchGuard.IsValidPort(entry.Port)) return null;
        return Find() is { } exe ? ProcessHelper.Start(exe, BuildArguments(entry, password)) : null;
    }

    /// <summary>Argumente: Adresse (mit Port, falls abweichend), dann Benutzer und Passwort – ohne Benutzer nur die Adresse.</summary>
    public static IReadOnlyList<string> BuildArguments(Entry entry, string? password)
    {
        var host = entry.Host ?? "";
        var address = host;
        if (entry.Port is { } port && port != DefaultPort && !IsMacAddress(host))
            address = (host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host) + ":" + port.ToString(CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(entry.Username) ? [address] : [address, entry.Username, password ?? ""];
    }

    /// <summary>MAC-Adresse (Verbindung über Layer 2 im selben Netz) – dort gibt es keinen Port.</summary>
    public static bool IsMacAddress(string host)
    {
        var parts = host.Split(':', '-');
        return parts.Length == 6 && parts.All(p => p.Length == 2 && p.All(char.IsAsciiHexDigit));
    }

    /// <summary>Selbst gewählter Pfad (Einstellungen); hat Vorrang vor der Suche.</summary>
    public static string? ProgramPath { get; set; }

    /// <summary>Offizieller Download bei MikroTik für das laufende Betriebssystem.</summary>
    public static string DownloadUrl =>
        OperatingSystem.IsWindows() ? "https://download.mikrotik.com/routeros/winbox/4.5/WinBox_Windows.zip"
        : OperatingSystem.IsMacOS() ? "https://download.mikrotik.com/routeros/winbox/4.5/WinBox.dmg"
        : "https://download.mikrotik.com/routeros/winbox/4.5/WinBox_Linux.zip";

    /// <summary>WinBox suchen: gewählter Pfad, Programmordner, Downloads/Desktop (entpacktes ZIP), dann PATH.</summary>
    public static string? Find()
    {
        if (!string.IsNullOrWhiteSpace(ProgramPath) && File.Exists(ProgramPath)) return ProgramPath;
        if (Directory.Exists(WinBoxInstaller.InstallDirectory) && WinBoxInstaller.FindExecutable(WinBoxInstaller.InstallDirectory) is { } own) return own;
        if (Installed.Find(
                [@"MikroTik\WinBox\WinBox.exe", @"WinBox\WinBox.exe", @"Programs\WinBox\WinBox.exe", @"MikroTik\WinBox.exe"],
                ["/Applications/WinBox.app/Contents/MacOS/WinBox"],
                ["winbox", "winbox64", "WinBox"]) is { } found) return found;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home)) return null;
        var name = OperatingSystem.IsWindows() ? "WinBox.exe" : "WinBox";
        string[] places = ["Downloads", Path.Combine("Downloads", "WinBox_Windows"), Path.Combine("Downloads", "WinBox_Linux"), Path.Combine("Downloads", "WinBox"), "Desktop", Path.Combine("Desktop", "WinBox")];
        foreach (var place in places)
        {
            var candidate = Path.Combine(home, place, name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}

/// <summary>Citrix: ICA-Datei erzeugen und an Citrix Workspace übergeben (Passwort per Zwischenablage).</summary>
public sealed class CitrixLauncher : IConnectionLauncher
{
    public ConnectionType Type => ConnectionType.Citrix;

    public static string IcaFile(Entry e)
    {
        var app = e.Get(EntryOptions.CitrixApp);
        var section = app is null ? "Desktop" : "Application";
        var sb = new StringBuilder();
        sb.AppendLine("[WFClient]");
        sb.AppendLine("Version=2");
        sb.AppendLine("[ApplicationServers]");
        sb.AppendLine($"{section}=");
        sb.AppendLine($"[{section}]");
        sb.AppendLine($"Address={e.Host}:{(e.Port ?? 1494).ToString(CultureInfo.InvariantCulture)}");
        if (app is not null) sb.AppendLine($"InitialProgram=#{app}");
        sb.AppendLine("TransportDriver=TCP/IP");
        sb.AppendLine("WinStationDriver=ICA 3.0");
        if (e.Username is not null) sb.AppendLine($"Username={e.Username}");
        if (e.Domain is not null) sb.AppendLine($"Domain={e.Domain}");
        sb.AppendLine("DesiredHRES=1280");
        sb.AppendLine("DesiredVRES=800");
        sb.AppendLine("TWIMode=On");
        return sb.ToString();
    }

    public Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host) || !LaunchGuard.IsSafeUser(entry.Username) || !LaunchGuard.IsSafeUser(entry.Domain))
            return Task.FromResult(LaunchResult.Fail("Ungültiger Host, Benutzer oder Domäne."));
        if (entry.Get(EntryOptions.CitrixApp) is { } app && (!ArgGuard.IsSafeName(app, 100) || app.Contains('[') || app.Contains(']') || app.Contains('=')))
            return Task.FromResult(LaunchResult.Fail("Ungültiger Anwendungsname."));
        var file = TempFile.Write("itdesk.ica", IcaFile(entry));
        var exe = Installed.Find([@"Citrix\ICA Client\wfica32.exe"], [], ["wfica"]);
        var ok = exe is not null ? ProcessHelper.Start(exe, [file]) is not null : Installed.OpenUri(file);
        var copy = !string.IsNullOrEmpty(password);
        return Task.FromResult(ok ? new LaunchResult(true, copy ? $"Citrix-Sitzung zu {entry.Host} gestartet – Passwort liegt in der Zwischenablage." : $"Citrix-Sitzung zu {entry.Host} gestartet.", copy)
            : LaunchResult.Fail("Citrix Workspace ist nicht installiert."));
    }
}

/// <summary>Temporäre Dateien für externe Clients (ICA, X2Go); ohne Passwörter, werden nach zwei Minuten gelöscht.</summary>
internal static class TempFile
{
    public static string Write(string name, string content)
    {
        var dir = Path.Combine(Path.GetTempPath(), "itdesk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        _ = Task.Delay(TimeSpan.FromMinutes(2)).ContinueWith(_ =>
        {
            try { Directory.Delete(dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* noch in Benutzung */ }
        }, TaskScheduler.Default);
        return path;
    }
}
