// IT-Desk Release-Werkzeug
//
//   keygen   [--out <datei>]                       Neues Ed25519-Schlüsselpaar (geheimer Schlüssel in Datei, öffentlicher auf die Konsole)
//   manifest --version <v> [--channel stable|beta] --dir <ordner> --base-url <url> [--notes <datei>] [--critical <v>]
//                                                  itdesk-manifest.json aus den Paketen im Ordner erzeugen
//                                                  (Velopack: releases.<kanal>.json + *-full/-delta.nupkg im Ordner werden übernommen)
//   sign     --key <datei> [--manifest <datei>]     Manifest signieren (schreibt <manifest>.sig)
//   verify   --pub <base64> [--manifest <datei>] [--dir <ordner>]
//                                                  Signatur und (optional) Prüfsummen der Pakete prüfen
//
// Der geheime Schlüssel gehört NICHT ins Repository und nicht als Klartext in die CI. Signiert wird lokal
// (oder per Hardware-Token), danach werden Manifest + Signatur an das Release gehängt. Ablauf: docs/RELEASES.md

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ITDesk.Core.Updates;
using ITDesk.Crypto;

return Run(args);

static int Run(string[] args)
{
    if (args.Length == 0) return Usage();
    var opts = ParseOptions(args.Skip(1).ToArray());
    try
    {
        return args[0] switch
        {
            "keygen" => KeyGen(opts),
            "manifest" => CreateManifest(opts),
            "sign" => Sign(opts),
            "verify" => Verify(opts),
            _ => Usage(),
        };
    }
    catch (Exception ex) when (ex is UpdateException or IOException or FormatException or ArgumentException)
    {
        Console.Error.WriteLine($"Fehler: {ex.Message}");
        return 1;
    }
}

static int Usage()
{
    Console.Error.WriteLine("Verwendung: itdesk-release keygen|manifest|sign|verify [Optionen] – Details siehe docs/RELEASES.md");
    return 2;
}

static Dictionary<string, string> ParseOptions(string[] args)
{
    var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < args.Length; i++)
    {
        if (!args[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"Unerwartetes Argument: {args[i]}");
        d[args[i][2..]] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
    }
    return d;
}

static string Require(Dictionary<string, string> o, string name) =>
    o.TryGetValue(name, out var v) ? v : throw new ArgumentException($"--{name} fehlt.");

static int KeyGen(Dictionary<string, string> o)
{
    var path = o.GetValueOrDefault("out") ?? "itdesk-update-key.txt";
    if (File.Exists(path)) throw new IOException($"{path} existiert bereits – nicht überschrieben.");
    var (priv, pub) = UpdateSigning.GenerateKeyPair();
    File.WriteAllText(path, priv + "\n");
    Console.WriteLine($"Geheimer Schlüssel: {Path.GetFullPath(path)}");
    Console.WriteLine("  → sicher aufbewahren (Passwortmanager/Offline-Medium), NICHT ins Repository einchecken.");
    Console.WriteLine();
    Console.WriteLine("Öffentlicher Schlüssel (in src/ITDesk.App/Services/UpdateService.cs bei PublicKey eintragen):");
    Console.WriteLine(pub);
    return 0;
}

static int CreateManifest(Dictionary<string, string> o)
{
    var version = AppVersion.Parse(Require(o, "version"));
    var channel = o.GetValueOrDefault("channel") ?? (version.IsPrerelease ? "beta" : "stable");
    if (channel is not ("stable" or "beta")) throw new ArgumentException("--channel muss stable oder beta sein.");
    var dir = Require(o, "dir");
    var baseUrl = Require(o, "base-url").TrimEnd('/') + "/";
    if (!baseUrl.StartsWith("https://", StringComparison.Ordinal)) throw new ArgumentException("--base-url muss HTTPS sein.");

    var manifest = new ReleaseManifest
    {
        Version = version.ToString(),
        Channel = channel,
        Published = DateTimeOffset.UtcNow,
        Critical = o.GetValueOrDefault("critical"),
        Notes = o.TryGetValue("notes", out var notes)
            ? [.. File.ReadAllLines(notes).Select(l => l.Trim().TrimStart('-', '*').Trim()).Where(l => l.Length > 0)]
            : [],
    };

    foreach (var file in Directory.GetFiles(dir).Order(StringComparer.Ordinal))
    {
        var name = Path.GetFileName(file);
        if (name.StartsWith("itdesk-manifest", StringComparison.Ordinal)) continue;
        if (Classify(name) is not { } info)
        {
            Console.WriteLine($"  übersprungen: {name}");
            continue;
        }
        var asset = new ReleaseAsset
        {
            Platform = info.Platform,
            Kind = info.Kind,
            FileName = name,
            Url = baseUrl + Uri.EscapeDataString(name),
            Size = new FileInfo(file).Length,
            Sha256 = ReleaseAsset.HashFile(file),
        };
        ReleaseValidator.CheckAsset(asset);
        manifest.Assets.Add(asset);
        Console.WriteLine($"  {asset.Platform,-12} {asset.Kind,-9} {name} ({asset.Size:N0} Byte)");
    }
    if (manifest.Assets.Count == 0) throw new IOException("Keine Pakete gefunden (erwartet z. B. ITDesk-1.2.3-win-x64.zip).");
    AddVelopack(manifest, version, dir, baseUrl);

    var outPath = Path.Combine(dir, ReleaseManifest.FileName);
    File.WriteAllBytes(outPath, manifest.ToJson());
    Console.WriteLine($"Manifest geschrieben: {outPath}");
    return 0;
}

// Velopack-Pakete der Version aus releases.<kanal>.json (von „vpk pack“) übernehmen. Hashes werden selbst berechnet und
// müssen zu den Angaben von vpk passen; die App vertraut nur dem signierten Manifest, nie releases.*.json.
static void AddVelopack(ReleaseManifest manifest, AppVersion version, string dir, string baseUrl)
{
    foreach (var feedPath in Directory.GetFiles(dir, "releases.*.json").Order(StringComparer.Ordinal))
    {
        var channel = Path.GetFileName(feedPath)["releases.".Length..^".json".Length];
        var platform = channel switch
        {
            "win" => "win-x64",
            _ when channel.Contains('-') => channel,
            _ => throw new ArgumentException($"Velopack-Kanal „{channel}“: Plattform unbekannt (erwartet z. B. win oder linux-x64)."),
        };
        using var feed = JsonDocument.Parse(File.ReadAllBytes(feedPath));
        foreach (var a in feed.RootElement.GetProperty("Assets").EnumerateArray())
        {
            if (!AppVersion.TryParse(a.GetProperty("Version").GetString(), out var v) || v != version) continue;
            var type = a.GetProperty("Type") is { ValueKind: JsonValueKind.Number } t
                ? (t.GetInt32() == 1 ? VelopackPackage.TypeDelta : VelopackPackage.TypeFull)
                : a.GetProperty("Type").GetString();
            if (type is not (VelopackPackage.TypeFull or VelopackPackage.TypeDelta)) continue;

            var name = a.GetProperty("FileName").GetString()!;
            var file = Path.Combine(dir, name);
            if (!File.Exists(file)) throw new IOException($"Velopack-Paket fehlt: {name}");
            var sha256 = ReleaseAsset.HashFile(file);
            if (a.TryGetProperty("SHA256", out var s256) && s256.GetString() is { Length: > 0 } vpkHash
                && !string.Equals(vpkHash, sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"SHA-256 von {name} passt nicht zu {Path.GetFileName(feedPath)}.");
            string sha1;
            using (var fs = File.OpenRead(file)) sha1 = Convert.ToHexStringLower(SHA1.HashData(fs));

            var package = new VelopackPackage
            {
                Platform = platform,
                PackageId = a.GetProperty("PackageId").GetString()!,
                Version = version.ToString(),
                Type = type,
                FileName = name,
                Url = baseUrl + Uri.EscapeDataString(name),
                Size = new FileInfo(file).Length,
                Sha256 = sha256,
                Sha1 = sha1,
            };
            ReleaseValidator.CheckVelopack(package, version);
            (manifest.Velopack ??= []).Add(package);
            Console.WriteLine($"  {platform,-12} Velopack  {name} ({package.Size:N0} Byte, {type})");
        }
    }
}

// Dateinamen-Konvention: ITDesk-<version>-<plattform>.<endung>, z. B. ITDesk-1.2.0-win-x64.msi
static (string Platform, AssetKind Kind)? Classify(string name)
{
    string[] platforms = ["win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64"];
    var platform = platforms.FirstOrDefault(p => name.Contains($"-{p}", StringComparison.OrdinalIgnoreCase));
    if (platform is null) return null;
    AssetKind? kind = Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".zip" => AssetKind.Zip,
        ".msi" => AssetKind.Msi,
        ".exe" => AssetKind.Installer,
        ".appimage" => AssetKind.AppImage,
        ".dmg" => AssetKind.Dmg,
        ".gz" when name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) => AssetKind.TarGz,
        _ => null,
    };
    return kind is { } k ? (platform, k) : null;
}

static int Sign(Dictionary<string, string> o)
{
    var manifestPath = o.GetValueOrDefault("manifest") ?? ReleaseManifest.FileName;
    var key = File.ReadAllText(Require(o, "key"));
    var data = File.ReadAllBytes(manifestPath);
    ReleaseManifest.Parse(data); // nur gültige Manifeste signieren
    var sig = UpdateSigning.Sign(key, data);
    File.WriteAllText(manifestPath + ".sig", Convert.ToBase64String(sig) + "\n", Encoding.ASCII);
    Console.WriteLine($"Signatur geschrieben: {manifestPath}.sig");
    return 0;
}

static int Verify(Dictionary<string, string> o)
{
    var manifestPath = o.GetValueOrDefault("manifest") ?? ReleaseManifest.FileName;
    var pub = Require(o, "pub");
    var data = File.ReadAllBytes(manifestPath);
    var sig = File.ReadAllBytes(manifestPath + ".sig");
    if (!UpdateSigning.Verify(pub, data, sig))
    {
        Console.Error.WriteLine("Signatur UNGÜLTIG.");
        return 1;
    }
    var manifest = ReleaseManifest.Parse(data);
    Console.WriteLine($"Signatur gültig: {manifest.Product} {manifest.Version} ({manifest.Channel}), {manifest.Assets.Count} Pakete");

    if (o.TryGetValue("dir", out var dir))
    {
        var ok = true;
        foreach (var a in manifest.Assets)
        {
            var path = Path.Combine(dir, a.FileName);
            bool match;
            using (var fs = File.OpenRead(path)) match = a.Matches(fs);
            Console.WriteLine($"  {(match ? "OK  " : "FEHL")} {a.FileName}");
            ok &= match;
        }
        if (!ok) return 1;
    }
    return 0;
}
