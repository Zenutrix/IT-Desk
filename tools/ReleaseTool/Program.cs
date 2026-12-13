// IT-Desk Release-Werkzeug
//
//   keygen   [--out <datei>]                       Neues Ed25519-Schlüsselpaar (geheimer Schlüssel in Datei, öffentlicher auf die Konsole)
//   manifest --version <v> [--channel stable|beta] --dir <ordner> --base-url <url> [--notes <datei>] [--critical <v>]
//                                                  itdesk-manifest.json aus den Paketen im Ordner erzeugen
//                                                  (Velopack: releases.<kanal>.json + *-full/-delta.nupkg im Ordner werden übernommen)
//            [--repository <besitzer/name> --commit <sha> --run-id <id>]   Herkunft eintragen (macht die CI)
//   sign     --key <datei> [--manifest <datei>] [--artifacts <ordner>]
//                                                  Manifest signieren (schreibt <manifest>.sig). Prüft vorher Tag,
//                                                  Commit auf main, CI-Lauf und Paket-Prüfsummen gegen die CI-Artefakte
//                                                  (lädt sie mit „gh run download“, falls --artifacts fehlt)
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
    catch (Exception ex) when (ex is UpdateException or IOException or FormatException or ArgumentException
                                   or JsonException or KeyNotFoundException or System.ComponentModel.Win32Exception)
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
    if (o.TryGetValue("repository", out var repo))
        manifest.Source = new ReleaseSource
        {
            Repository = repo,
            Commit = Require(o, "commit").ToLowerInvariant(),
            RunId = long.Parse(Require(o, "run-id"), System.Globalization.CultureInfo.InvariantCulture),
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
// Andere Pakete im selben Release (z. B. itdesk-backup-service-…) gehören nicht ins Update-Manifest der App.
static (string Platform, AssetKind Kind)? Classify(string name)
{
    if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^ITDesk-\d")) return null;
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
    var manifest = ReleaseManifest.Parse(data); // nur gültige Manifeste signieren
    CheckProvenance(manifest, o.GetValueOrDefault("artifacts"));
    var sig = UpdateSigning.Sign(key, data);
    File.WriteAllText(manifestPath + ".sig", Convert.ToBase64String(sig) + "\n", Encoding.ASCII);
    Console.WriteLine($"Signatur geschrieben: {manifestPath}.sig");
    return 0;
}

// Vor dem Signieren: Stammt das Manifest wirklich aus dem Release-Workflow für den Tag auf main, und sind die
// Pakete genau die, die der CI-Lauf gebaut hat? Ein nachträglich veränderter Release-Entwurf fällt hier auf.
static void CheckProvenance(ReleaseManifest m, string? artifactsDir)
{
    ReleaseProvenance.CheckSource(m);
    var s = m.Source!;
    var tag = "v" + m.Version;
    Console.WriteLine($"Herkunft: {s.Repository} {tag} Commit {s.Commit[..12]} Lauf {s.RunId}");

    var origin = RunTool("git", "remote", "get-url", "origin").Trim();
    if (!System.Text.RegularExpressions.Regex.IsMatch(origin, $@"github\.com[:/]{System.Text.RegularExpressions.Regex.Escape(s.Repository)}(\.git)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        throw new IOException($"Das Manifest nennt {s.Repository}, dieses Arbeitsverzeichnis gehört zu {origin}.");
    RunTool("git", "fetch", "--quiet", "origin", "main", $"refs/tags/{tag}:refs/tags/{tag}");
    var tagCommit = RunTool("git", "rev-parse", $"refs/tags/{tag}^{{commit}}").Trim();
    if (tagCommit != s.Commit) throw new IOException($"Der Tag {tag} zeigt auf {tagCommit}, das Manifest nennt {s.Commit}.");
    if (RunToolExit("git", "merge-base", "--is-ancestor", s.Commit, "origin/main") != 0)
        throw new IOException($"Commit {s.Commit} liegt nicht auf main.");
    Console.WriteLine("  OK   Tag und Commit liegen auf main");

    using (var run = JsonDocument.Parse(RunTool("gh", "run", "view", s.RunId.ToString(System.Globalization.CultureInfo.InvariantCulture),
               "--repo", s.Repository, "--json", "headSha,event,workflowName,conclusion")))
    {
        var r = run.RootElement;
        string Prop(string n) => r.GetProperty(n).GetString() ?? "";
        if (Prop("headSha") != s.Commit || Prop("event") != "push" || Prop("workflowName") != "Release" || Prop("conclusion") != "success")
            throw new IOException($"CI-Lauf {s.RunId} passt nicht: Workflow „{Prop("workflowName")}“, Ereignis {Prop("event")}, Commit {Prop("headSha")}, Ergebnis {Prop("conclusion")}.");
    }
    Console.WriteLine("  OK   CI-Lauf ist der erfolgreiche Release-Workflow für diesen Commit");

    var dir = artifactsDir;
    if (dir is null)
    {
        dir = Path.Combine(Path.GetTempPath(), "itdesk-release-" + Guid.NewGuid().ToString("N"));
        RunTool("gh", "run", "download", s.RunId.ToString(System.Globalization.CultureInfo.InvariantCulture), "--repo", s.Repository, "-D", dir);
    }
    var files = m.Assets.Select(a => (a.FileName, a.Size, a.Sha256))
        .Concat(m.Velopack?.Select(p => (p.FileName, p.Size, p.Sha256)) ?? []);
    foreach (var (name, size, sha) in files)
    {
        var found = Directory.GetFiles(dir, name, SearchOption.AllDirectories);
        if (found.Length != 1) throw new IOException($"{name}: im CI-Lauf {(found.Length == 0 ? "nicht gefunden" : "mehrfach vorhanden")}.");
        if (new FileInfo(found[0]).Length != size || !string.Equals(ReleaseAsset.HashFile(found[0]), sha, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"{name}: weicht vom Paket des CI-Laufs ab.");
        Console.WriteLine($"  OK   {name}");
    }
}

static string RunTool(string file, params string[] args)
{
    var (code, output, error) = Exec(file, args);
    if (code != 0) throw new IOException($"{file} {string.Join(' ', args)} schlug fehl: {error.Trim()}");
    return output;
}

static int RunToolExit(string file, params string[] args) => Exec(file, args).Code;

static (int Code, string Output, string Error) Exec(string file, string[] args)
{
    var psi = new System.Diagnostics.ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var a in args) psi.ArgumentList.Add(a);
    using var p = System.Diagnostics.Process.Start(psi) ?? throw new IOException($"{file} konnte nicht gestartet werden.");
    var err = p.StandardError.ReadToEndAsync();
    var output = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return (p.ExitCode, output, err.Result);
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
