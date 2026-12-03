// Legt eine Demo-Datei mit Beispieldaten an (nur fiktive Namen, Dokumentations-IPs 192.0.2.0/24 und example-Domains).
// Aufruf: dotnet run --project tools/DemoData -- [Pfad]
using ITDesk.Core;
using ITDesk.Data.Sqlite;

// Nur für Tests – kein echtes Passwort.
const string DemoPassword = "Demo-Passwort-2026";

var path = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/demo.itdesk");
Directory.CreateDirectory(Path.GetDirectoryName(path)!);
if (File.Exists(path)) File.Delete(path);

await using var file = await ItDeskFile.CreateAsync(path, DemoPassword);

async Task<Folder> F(string name, Folder? parent = null)
{
    var f = new Folder { Name = name, ParentId = parent?.Id };
    await file.SaveFolderAsync(f);
    return f;
}

async Task E(Folder? folder, ConnectionType type, string name, string target, string? user = null, string? domain = null, string? pw = null, string? desc = null, bool fav = false)
{
    var e = new Entry { Name = name, Type = type, FolderId = folder?.Id, Username = user, Domain = domain, Description = desc, IsFavorite = fav };
    if (type == ConnectionType.Web) e.Url = target; else e.Host = target;
    await file.SaveEntryAsync(e, pw is null ? PasswordChange.Keep : PasswordChange.Set(pw));
}

var kunden = await F("Kunden");
var alpha = await F("Alpha Hotel", kunden);
var alphaSrv = await F("Server", alpha);
var alphaNet = await F("Netzwerk", alpha);
await E(alphaSrv, ConnectionType.Rdp, "ALPHA-DC01", "192.0.2.10", "Administrator", "alpha.example", "demo", "Domänencontroller", fav: true);
await E(alphaSrv, ConnectionType.Rdp, "ALPHA-FS01", "192.0.2.11", "Administrator", "alpha.example", "demo", "Dateiserver");
await E(alphaSrv, ConnectionType.Ssh, "ALPHA-BACKUP", "192.0.2.20", "root", pw: "demo", desc: "Linux-Backupserver");
await E(alphaNet, ConnectionType.Web, "Firewall", "https://192.0.2.1", "admin", pw: "demo", desc: "Weboberfläche der Firewall");
await E(alphaNet, ConnectionType.Ssh, "Core-Switch", "192.0.2.2", "admin", pw: "demo");
await E(alphaNet, ConnectionType.Web, "WLAN-Controller", "https://wlan.alpha.example", "admin");

var beta = await F("Beta Bergbahnen", kunden);
await E(beta, ConnectionType.Rdp, "BETA-TS01", "terminal.beta.example", "it-admin", "beta.example", "demo", "Terminalserver", fav: true);
await E(beta, ConnectionType.Ssh, "BETA-NAS", "nas.beta.example", "admin", pw: "demo");

var gamma = await F("Gamma Camping", kunden);
await F("Router", gamma);
await E(gamma, ConnectionType.Web, "Kassensystem", "https://kasse.gamma.example");

var intern = await F("Intern");
await E(intern, ConnectionType.Rdp, "Eigener Arbeitsplatz", "localhost", desc: "Test-Eintrag");
await E(intern, ConnectionType.Web, "Ticketsystem", "https://tickets.example.com");

Console.WriteLine($"Demo-Datei angelegt: {path}");
