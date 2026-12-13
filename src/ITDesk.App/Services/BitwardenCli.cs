using System.Diagnostics;
using System.Text;
using ITDesk.Core;

namespace ITDesk.App.Services;

/// <summary>Einstellungen für den Abgleich mit Bitwarden (keine Geheimnisse – das Master-Passwort wird nie gespeichert).</summary>
public sealed class BitwardenSettings
{
    public bool Enabled { get; set; }

    /// <summary>E-Mail-Adresse des Bitwarden-Kontos (nur für die erste Anmeldung der CLI).</summary>
    public string? Email { get; set; }

    /// <summary>Eigener Server (Vaultwarden, selbst gehostet, EU-Region); leer = bitwarden.com.</summary>
    public string? ServerUrl { get; set; }

    /// <summary>Ordner in Bitwarden, in den IT-Desk schreibt.</summary>
    public string FolderName { get; set; } = "IT-Desk";

    /// <summary>Nur Web-Sitzungen übertragen (sonst alle Sitzungen mit Zugangsdaten).</summary>
    public bool WebOnly { get; set; } = true;

    /// <summary>Selbst gewählter Pfad zu bw(.exe); leer = im PATH suchen.</summary>
    public string? CliPath { get; set; }
}

/// <summary>Fehler der Bitwarden-CLI, für Benutzer formuliert.</summary>
public sealed class BitwardenException(string message) : Exception(message);

/// <summary>
/// Ruft die offizielle Bitwarden-CLI (<c>bw</c>) auf. Geheimnisse gehen nie über die Kommandozeile (dort für andere Prozesse
/// sichtbar): das Master-Passwort per Umgebungsvariable, Logins kodiert über stdin. Der Sitzungsschlüssel lebt nur im Speicher.
/// </summary>
public sealed class BitwardenCli(string executable) : IPasswordVault
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    public string Executable { get; } = executable;

    /// <summary>Sitzungsschlüssel nach dem Entsperren (nur im Speicher; beim Beenden von IT-Desk weg).</summary>
    public string? Session { get; private set; }

    /// <summary>bw(.exe) suchen: selbst gewählter Pfad, sonst PATH (eigenständige bw.exe oder npm-Installation bw.cmd).</summary>
    /// <summary>
    /// Nur harmlose Zeichen: Eine per npm installierte CLI ist eine .cmd-Datei und läuft über cmd.exe – dort könnten Zeichen
    /// wie &amp; oder ^ in Argumenten sonst Befehle einschleusen.
    /// </summary>
    public static bool IsSafeEmail(string email) =>
        System.Text.RegularExpressions.Regex.IsMatch(email, @"^[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}$");

    public static bool IsSafeServerUrl(string url) =>
        System.Text.RegularExpressions.Regex.IsMatch(url, @"^https://[A-Za-z0-9.\-]+(:[0-9]{1,5})?(/[A-Za-z0-9._~/\-]*)?$");

    public static string? Find(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return File.Exists(configured) ? configured : null;
        string[] names = OperatingSystem.IsWindows() ? ["bw.exe", "bw.cmd"] : ["bw"];
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (OperatingSystem.IsWindows())
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        foreach (var dir in dirs)
            foreach (var name in names)
            {
                try
                {
                    var path = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(path)) return path;
                }
                catch (ArgumentException) { } // kaputter PATH-Eintrag
            }
        return null;
    }

    public async Task<(BitwardenState State, string? Email, string? ServerUrl)> StatusAsync(CancellationToken ct) =>
        BitwardenJson.ParseStatus(await RunAsync(["status"], ct: ct));

    /// <summary>Server festlegen (nur vor der Anmeldung möglich).</summary>
    public Task ConfigServerAsync(string url, CancellationToken ct) => IsSafeServerUrl(url)
        ? RunAsync(["config", "server", url], ct: ct)
        : throw new BitwardenException("Die Server-Adresse enthält unzulässige Zeichen.");

    /// <param name="code">Code aus der Authenticator-App, falls das Konto zweistufig gesichert ist.</param>
    public async Task LoginAsync(string email, string password, string? code, CancellationToken ct)
    {
        if (!IsSafeEmail(email)) throw new BitwardenException("Die E-Mail-Adresse enthält unzulässige Zeichen.");
        if (code is { Length: > 0 } && !code.Trim().All(char.IsAsciiDigit)) throw new BitwardenException("Der Code besteht nur aus Ziffern.");
        List<string> args = ["login", email, "--passwordenv", "BW_PASSWORD", "--raw"];
        if (!string.IsNullOrWhiteSpace(code)) args.AddRange(["--method", "0", "--code", code.Trim()]);
        Session = (await RunAsync(args, password: password, ct: ct)).Trim();
    }

    public async Task UnlockAsync(string password, CancellationToken ct) =>
        Session = (await RunAsync(["unlock", "--passwordenv", "BW_PASSWORD", "--raw"], password: password, ct: ct)).Trim();

    public Task SyncAsync(CancellationToken ct) => RunAsync(["sync"], ct: ct);

    public async Task<string> EnsureFolderAsync(string name, CancellationToken ct)
    {
        if (BitwardenJson.FindFolder(await RunAsync(["list", "folders"], ct: ct), name) is { } id) return id;
        return BitwardenJson.CreatedId(await RunAsync(["create", "folder"], stdin: BitwardenJson.EncodeFolder(name), ct: ct))
            ?? throw new BitwardenException($"Der Ordner „{name}“ konnte in Bitwarden nicht angelegt werden.");
    }

    /// <summary>Alle von IT-Desk angelegten Logins, in jedem Ordner: Wer einen in Bitwarden verschiebt, soll kein Duplikat bekommen.</summary>
    public async Task<List<VaultLogin>> ListLoginsAsync(CancellationToken ct) =>
        BitwardenJson.ParseLogins(await RunAsync(["list", "items"], ct: ct));

    public Task CreateAsync(VaultLogin login, string folderId, CancellationToken ct) =>
        RunAsync(["create", "item"], stdin: BitwardenJson.EncodeLogin(login, folderId), ct: ct);

    public Task EditAsync(VaultLogin login, string folderId, CancellationToken ct) =>
        RunAsync(["edit", "item", CheckedId(login.Id)], stdin: BitwardenJson.EncodeLogin(login, folderId), ct: ct);

    /// <summary>In den Papierkorb von Bitwarden (dort 30 Tage wiederherstellbar).</summary>
    public Task DeleteAsync(string id, CancellationToken ct) => RunAsync(["delete", "item", CheckedId(id)], ct: ct);

    private static string CheckedId(string? id) => BitwardenJson.IsItemId(id)
        ? id!
        : throw new BitwardenException("Bitwarden hat eine ungültige Eintrags-ID geliefert. Der Abgleich wurde abgebrochen.");

    private async Task<string> RunAsync(IReadOnlyList<string> args, string? stdin = null, string? password = null, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--nointeraction");
        psi.Environment["BW_NOINTERACTION"] = "true";
        if (Session is { Length: > 0 } session) psi.Environment["BW_SESSION"] = session;
        if (password is not null) psi.Environment["BW_PASSWORD"] = password;

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new BitwardenException($"Die Bitwarden-CLI ließ sich nicht starten ({ex.Message}).");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            if (stdin is not null) await process.StandardInput.WriteAsync(stdin.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            var output = await stdout;
            if (process.ExitCode == 0) return output;
            var message = (await stderr).Trim();
            if (message.Length == 0) message = output.Trim();
            throw new BitwardenException(Friendly(message));
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            throw new BitwardenException("Die Bitwarden-CLI antwortet nicht (Zeitüberschreitung).");
        }
    }

    private static string Friendly(string message) => message switch
    {
        _ when message.Contains("Invalid master password", StringComparison.OrdinalIgnoreCase) => "Das Bitwarden-Master-Passwort ist falsch.",
        _ when message.Contains("Two-step login", StringComparison.OrdinalIgnoreCase)
            || message.Contains("two-step", StringComparison.OrdinalIgnoreCase) => "Das Konto verlangt einen Code aus der Authenticator-App.",
        _ when message.Contains("new device", StringComparison.OrdinalIgnoreCase)
            || message.Contains("verification", StringComparison.OrdinalIgnoreCase) =>
            "Bitwarden verlangt eine Bestätigung des neuen Geräts. Bitte einmalig im Terminal „bw login“ ausführen, danach genügt hier das Master-Passwort.",
        _ when message.Length > 300 => message[..300] + " …",
        _ => message.Length == 0 ? "Die Bitwarden-CLI meldet einen unbekannten Fehler." : message,
    };
}
