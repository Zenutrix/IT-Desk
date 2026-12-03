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

Console.WriteLine($"Demo-Datei angelegt: {path}");
