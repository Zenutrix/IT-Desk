// Legt Beispieldaten an (nur fiktive Namen, Dokumentations-IPs 192.0.2.0/24 und example-Domains).
// Aufruf:
//   dotnet run --project tools/DemoData -- [Pfad]       Demo-Datei (Standard: artifacts/demo.itdesk)
//   dotnet run --project tools/DemoData -- --postgres   Test-PostgreSQL aus tools/dev-postgres einrichten und befüllen
//                                                        (Datenbank itdesk, Anmeldung „admin“ mit dem Demo-Passwort)
using ITDesk.Core;
using ITDesk.Data.PostgreSql;
using ITDesk.Data.Server;
using ITDesk.Data.Sqlite;

// Nur für Tests – kein echtes Passwort.
const string DemoPassword = "Demo-Passwort-2026";

// Fiktiver Ersteller statt des Windows-Benutzers (die Demo-Daten landen in Screenshots).
ItDeskFile.AuthorName = "admin";

IDataSource file;
if (args.FirstOrDefault() == "--postgres")
{
    file = await OpenDemoServerAsync();
}
else
{
    var path = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/demo.itdesk");
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    if (File.Exists(path)) File.Delete(path);
    file = await ItDeskFile.CreateAsync(path, DemoPassword);
    Console.WriteLine($"Demo-Datei: {path}");
}
await using var _ = file;

async Task<Folder> F(string name, Folder? parent = null, string? icon = null, string? color = null)
{
    var f = new Folder { Name = name, ParentId = parent?.Id, Icon = icon, Color = color };
    await file.SaveFolderAsync(f);
    return f;
}

async Task E(Folder? folder, ConnectionType type, string name, string target, string? user = null, string? domain = null, string? pw = null, string? desc = null, bool fav = false, string? icon = null, string? color = null)
{
    var e = new Entry { Name = name, Type = type, FolderId = folder?.Id, Username = user, Domain = domain, Description = desc, IsFavorite = fav, Icon = icon, Color = color };
    if (type == ConnectionType.Web) e.Url = target; else e.Host = target;
    await file.SaveEntryAsync(e, pw is null ? PasswordChange.Keep : PasswordChange.Set(pw));
}

var kunden = await F("Kunden", icon: "users");
var alpha = await F("Alpha Hotel", kunden, "hotel", "blue");
var alphaSrv = await F("Server", alpha, "server");
var alphaNet = await F("Netzwerk", alpha, "switch");
await E(alphaSrv, ConnectionType.Rdp, "ALPHA-DC01", "192.0.2.10", "Administrator", "alpha.example", "demo", "Domänencontroller", fav: true);
await E(alphaSrv, ConnectionType.Rdp, "ALPHA-FS01", "192.0.2.11", "Administrator", "alpha.example", "demo", "Dateiserver");
await E(alphaSrv, ConnectionType.Ssh, "ALPHA-BACKUP", "192.0.2.20", "root", pw: "demo", desc: "Linux-Backupserver", icon: "storage");
await E(alphaNet, ConnectionType.Web, "Firewall", "https://192.0.2.1", "admin", pw: "demo", desc: "Weboberfläche der Firewall", icon: "firewall", color: "red");
await E(alphaNet, ConnectionType.Ssh, "Core-Switch", "192.0.2.2", "admin", pw: "demo", icon: "switch");
await E(alphaNet, ConnectionType.Web, "WLAN-Controller", "https://wlan.alpha.example", "admin", icon: "wifi");

var beta = await F("Beta Bergbahnen", kunden, "mountain", "teal");
await E(beta, ConnectionType.Rdp, "BETA-TS01", "terminal.beta.example", "it-admin", "beta.example", "demo", "Terminalserver", fav: true);
await E(beta, ConnectionType.Ssh, "BETA-NAS", "nas.beta.example", "admin", pw: "demo", icon: "storage");

var gamma = await F("Gamma Camping", kunden, "tent", "green");
await F("Router", gamma, "router");
await E(gamma, ConnectionType.Web, "Kassensystem", "https://kasse.gamma.example");

var intern = await F("Intern", icon: "building", color: "violet");
await E(intern, ConnectionType.Rdp, "Eigener Arbeitsplatz", "localhost", desc: "Test-Eintrag");
await E(intern, ConnectionType.Web, "Ticketsystem", "https://tickets.example.com");

// Fernwartung (fiktive IDs)
var fern = await F("Fernwartung", intern, "users");
await E(fern, ConnectionType.Vnc, "Kiosk-PC Empfang", "192.0.2.40", pw: "demo", desc: "VNC-Zugang");
await E(fern, ConnectionType.TeamViewer, "Buchhaltung (TeamViewer)", "123456789", pw: "demo");
await E(fern, ConnectionType.AnyDesk, "Lager-PC (AnyDesk)", "987654321", pw: "demo");

// SSH mit Einmalcode (Demo-Geheimnis aus RFC-Beispielen, kein echter Zugang)
var vpn = new Entry { Name = "VPN-Gateway (OTP)", Type = ConnectionType.Ssh, FolderId = intern.Id, Host = "192.0.2.50", Username = "admin", Icon = "shield" };
await file.SaveEntryAsync(vpn, PasswordChange.Set("demo"), PasswordChange.Set("otpauth://totp/Demo:admin?secret=JBSWY3DPEHPK3PXP&issuer=Demo"));

// Gemeinsames Hervorhebungs-Regelset (Standard)
var net = ITDesk.Core.TextHighlighter.Templates[0];
await file.SaveHighlightSetAsync(new HighlightSet { Name = net.Name, IsDefault = true, Rules = net.Rules.ConvertAll(r => r.Clone()) });

Console.WriteLine("Demo-Daten angelegt.");

// Test-PostgreSQL (tools/dev-postgres) einrichten. Nur auf einen leeren Server: vorhandene Daten bleiben unangetastet.
static async Task<IDataSource> OpenDemoServerAsync()
{
    var env = Path.GetFullPath("tools/dev-postgres/.env");
    var super = File.ReadLines(env).Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("POSTGRES_PASSWORD=", StringComparison.Ordinal))?[18..]
        ?? throw new InvalidOperationException("POSTGRES_PASSWORD fehlt in tools/dev-postgres/.env");
    // Lokale Kopie dieses Werkzeugs nicht im Benutzerprofil ablegen.
    Environment.SetEnvironmentVariable("ITDESK_CACHE_DIR", Path.Combine(Path.GetTempPath(), $"itdesk-demodata-{Environment.ProcessId}"));
    ServerProviders.Register(PgProvider.Instance);

    var setup = new ServerProfile("127.0.0.1", 55432, "itdesk", "postgres", TlsMode.Disable);
    var probe = await PgProvider.Instance.ProbeAsync(setup, super);
    if (probe.Status != ServerStatus.Ready)
    {
        Console.WriteLine($"Server wird eingerichtet ({probe.Status}) …");
        await PgProvider.Instance.SetupAsync(setup, super, "admin", DemoPassword, new Progress<string>(Console.WriteLine));
    }
    var ds = await ServerDataSource.OpenAsync(setup with { Username = "admin" }, DemoPassword);
    if ((await ds.GetFoldersAsync()).Count > 0 || (await ds.GetEntriesAsync()).Count > 0)
    {
        await ds.DisposeAsync();
        throw new InvalidOperationException("Der Server enthält schon Daten. Zum Neuaufsetzen: docker compose -f tools/dev-postgres/docker-compose.yml down -v");
    }
    Console.WriteLine("Demo-Server: 127.0.0.1:55432, Datenbank itdesk, Benutzer admin");
    return ds;
}
