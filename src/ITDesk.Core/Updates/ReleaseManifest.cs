using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ITDesk.Core.Updates;

/// <summary>
/// Beschreibung eines Releases (Datei <c>itdesk-manifest.json</c>). Die Datei wird byteweise mit Ed25519 signiert
/// (<c>itdesk-manifest.json.sig</c>); die App installiert nur, wenn Signatur, Version und SHA-256 passen.
/// </summary>
public sealed class ReleaseManifest
{
    public const string FileName = "itdesk-manifest.json";
    public const string SignatureFileName = FileName + ".sig";
    public const string ProductName = "IT-Desk";

    public string Product { get; set; } = ProductName;
    public string Version { get; set; } = "";
    public string Channel { get; set; } = "stable";
    public DateTimeOffset Published { get; set; }

    /// <summary>Kurze Änderungsliste (Klartext, eine Zeile pro Punkt).</summary>
    public List<string> Notes { get; set; } = [];

    /// <summary>Ältere Versionen müssen mindestens auf diese aktualisieren (z. B. wegen Sicherheitsproblemen).</summary>
    public string? Critical { get; set; }

    public List<ReleaseAsset> Assets { get; set; } = [];

    /// <summary>
    /// Velopack-Pakete (Voll- und Delta-Paket) für installierte Versionen. Ältere Programmversionen kennen das Feld nicht und
    /// ignorieren es; sie nutzen weiter <see cref="Assets"/> (z. B. den Setup-Installer).
    /// </summary>
    public List<VelopackPackage>? Velopack { get; set; }

    /// <summary>
    /// Herkunft: Repository, Commit und CI-Lauf, aus dem die Pakete stammen. Wird mitsigniert; das Release-Werkzeug
    /// prüft diese Angaben vor dem Signieren gegen Git und den CI-Lauf. Die App wertet das Feld nicht aus.
    /// </summary>
    public ReleaseSource? Source { get; set; }

    /// <summary>Velopack-Pakete für die Plattform (z. B. „win-x64“).</summary>
    public IReadOnlyList<VelopackPackage> VelopackFor(string platform) =>
        Velopack?.Where(p => string.Equals(p.Platform, platform, StringComparison.OrdinalIgnoreCase)).ToList() ?? [];

    public static ReleaseManifest Parse(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize(json, ReleaseJsonContext.Default.ReleaseManifest)
        ?? throw new UpdateException("Das Release-Manifest ist leer.");

    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, ReleaseJsonContext.Default.ReleaseManifest);

    /// <summary>Paket für die laufende Plattform (z. B. „win-x64“).</summary>
    public ReleaseAsset? AssetFor(string platform) =>
        Assets.Where(a => string.Equals(a.Platform, platform, StringComparison.OrdinalIgnoreCase))
              .OrderBy(a => a.Kind switch { AssetKind.Msi => 0, AssetKind.Installer => 1, _ => 2 })
              .FirstOrDefault();

    /// <summary>Plattformkennung der laufenden App im Format der Release-Assets.</summary>
    public static string CurrentPlatform()
    {
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            _ => "x64",
        };
        return $"{os}-{arch}";
    }
}

public enum AssetKind { Zip, Msi, Installer, AppImage, TarGz, Dmg }

public sealed class ReleaseAsset
{
    public string Platform { get; set; } = "";
    public AssetKind Kind { get; set; }
    public string FileName { get; set; } = "";
    public string Url { get; set; } = "";
    public long Size { get; set; }

    /// <summary>SHA-256 als Kleinbuchstaben-Hex.</summary>
    public string Sha256 { get; set; } = "";

    /// <summary>Datei gegen Größe und SHA-256 des Manifests prüfen.</summary>
    public bool Matches(Stream content)
    {
        var hash = SHA256.HashData(content);
        return content.Length == Size && CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(Sha256));
    }

    public static string HashFile(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }
}

/// <summary>
/// Velopack-Paket im signierten Manifest. Die App gibt Velopack nur diese Einträge als Quelle (eigene Update-Quelle),
/// Größe und SHA-256 stammen also aus dem signierten Manifest. Velopack lädt nie selbst von einer Adresse.
/// </summary>
public sealed class VelopackPackage
{
    public const string TypeFull = "Full";
    public const string TypeDelta = "Delta";

    public string Platform { get; set; } = "";
    public string PackageId { get; set; } = "";

    /// <summary>Zielversion des Pakets (bei Delta: die Version, auf die aktualisiert wird).</summary>
    public string Version { get; set; } = "";

    /// <summary>„Full“ oder „Delta“.</summary>
    public string Type { get; set; } = TypeFull;
    public string FileName { get; set; } = "";
    public string Url { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";

    /// <summary>SHA-1 (von Velopack zusätzlich erwartet; nicht sicherheitsrelevant, maßgeblich ist SHA-256).</summary>
    public string? Sha1 { get; set; }

    public ReleaseAsset AsAsset() => new() { Platform = Platform, FileName = FileName, Url = Url, Size = Size, Sha256 = Sha256 };
}

public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Versionsnummern im Format <c>1.2.3</c> oder <c>1.2.3-beta.4</c> (SemVer-Reihenfolge, Build-Metadaten werden ignoriert).</summary>
public readonly record struct AppVersion(int Major, int Minor, int Patch, string? Pre) : IComparable<AppVersion>
{
    public static bool TryParse(string? text, out AppVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim().TrimStart('v', 'V');
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        string? pre = null;
        var dash = s.IndexOf('-');
        if (dash >= 0)
        {
            pre = s[(dash + 1)..];
            s = s[..dash];
            if (pre.Length == 0) return false;
        }
        var parts = s.Split('.');
        if (parts.Length is < 2 or > 3) return false;
        if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor)) return false;
        var patch = 0;
        if (parts.Length == 3 && !int.TryParse(parts[2], out patch)) return false;
        if (major < 0 || minor < 0 || patch < 0) return false;
        version = new AppVersion(major, minor, patch, pre);
        return true;
    }

    public static AppVersion Parse(string text) =>
        TryParse(text, out var v) ? v : throw new FormatException($"Ungültige Versionsnummer: {text}");

    public bool IsPrerelease => Pre is not null;

    /// <summary>
    /// Erfüllt diese Version eine Mindestversion (Dateien, Team-Datenbanken)? Verglichen wird nur Major.Minor.Patch:
    /// eine Vorabversion wie 0.1.0-beta.1 kennt das Format von 0.1.0 und darf öffnen, was „mindestens 0.1.0“ verlangt.
    /// </summary>
    public bool MeetsMinimum(AppVersion minimum) => (this with { Pre = null }).CompareTo(minimum with { Pre = null }) >= 0;

    public int CompareTo(AppVersion other)
    {
        var c = Major.CompareTo(other.Major);
        if (c == 0) c = Minor.CompareTo(other.Minor);
        if (c == 0) c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;
        if (Pre is null) return other.Pre is null ? 0 : 1;
        if (other.Pre is null) return -1;
        var a = Pre.Split('.');
        var b = other.Pre.Split('.');
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var an = int.TryParse(a[i], out var ai);
            var bn = int.TryParse(b[i], out var bi);
            c = an && bn ? ai.CompareTo(bi) : an ? -1 : bn ? 1 : string.CompareOrdinal(a[i], b[i]);
            if (c != 0) return c;
        }
        return a.Length.CompareTo(b.Length);
    }

    public static bool operator <(AppVersion a, AppVersion b) => a.CompareTo(b) < 0;
    public static bool operator >(AppVersion a, AppVersion b) => a.CompareTo(b) > 0;
    public static bool operator <=(AppVersion a, AppVersion b) => a.CompareTo(b) <= 0;
    public static bool operator >=(AppVersion a, AppVersion b) => a.CompareTo(b) >= 0;

    public override string ToString() => Pre is null ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{Pre}";
}

/// <summary>
/// Prüft ein heruntergeladenes Manifest gegen die Regeln aus docs/UPDATES.md:
/// gültige Signatur, richtiges Produkt/Kanal, neuer als installiert (kein Downgrade), nur HTTPS-Downloads von erlaubten Hosts.
/// </summary>
public static class ReleaseValidator
{
    /// <summary>Hosts, von denen Pakete geladen werden dürfen (GitHub-Releases).</summary>
    public static readonly IReadOnlyList<string> AllowedHosts = ["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"];

    public const int MaxManifestBytes = 256 * 1024;

    public sealed record Result(ReleaseManifest Manifest, AppVersion Version, ReleaseAsset? Asset, bool IsCritical);

    /// <param name="verifySignature">Signaturprüfung (Ed25519, öffentlicher Schlüssel fest in der App).</param>
    /// <returns>null, wenn kein neueres Release vorliegt.</returns>
    public static Result? Validate(byte[] manifestJson, byte[] signature, Func<byte[], byte[], bool> verifySignature,
        AppVersion installed, string channel, string platform, AppVersion? pinned = null)
    {
        if (manifestJson.Length > MaxManifestBytes) throw new UpdateException("Das Release-Manifest ist zu groß.");
        if (!verifySignature(manifestJson, signature))
            throw new UpdateException("Die Signatur des Release-Manifests ist ungültig – Update wird nicht angeboten.");

        var manifest = ReleaseManifest.Parse(manifestJson);
        if (manifest.Product != ReleaseManifest.ProductName) throw new UpdateException("Das Manifest gehört nicht zu IT-Desk.");
        if (!AppVersion.TryParse(manifest.Version, out var version)) throw new UpdateException($"Ungültige Version im Manifest: {manifest.Version}");
        if (!string.Equals(manifest.Channel, channel, StringComparison.OrdinalIgnoreCase) && !(channel == "beta" && manifest.Channel == "stable"))
            throw new UpdateException($"Das Manifest gehört zum Kanal „{manifest.Channel}“, erwartet war „{channel}“.");
        if (version.IsPrerelease && channel != "beta") return null;

        // Kein Downgrade, keine gleiche Version.
        if (version <= installed) return null;
        // Vom Administrator festgelegte Version nicht überschreiten.
        if (pinned is { } pin && version > pin) return null;

        var asset = manifest.AssetFor(platform);
        if (asset is not null) CheckAsset(asset);
        foreach (var p in manifest.VelopackFor(platform)) CheckVelopack(p, version);

        var critical = manifest.Critical is { } c && AppVersion.TryParse(c, out var cv) && installed < cv;
        return new Result(manifest, version, asset, critical);
    }

    /// <summary>Velopack-Paket prüfen: wie ein normales Paket, dazu Typ, Paket-ID und Version passend zum Manifest.</summary>
    public static void CheckVelopack(VelopackPackage package, AppVersion manifestVersion)
    {
        CheckAsset(package.AsAsset());
        if (package.Type is not (VelopackPackage.TypeFull or VelopackPackage.TypeDelta))
            throw new UpdateException($"Unbekannter Velopack-Pakettyp „{package.Type}“.");
        if (string.IsNullOrWhiteSpace(package.PackageId) || !package.PackageId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            throw new UpdateException("Velopack-Paket-ID ist ungültig.");
        if (!AppVersion.TryParse(package.Version, out var v) || v != manifestVersion)
            throw new UpdateException("Velopack-Paket gehört nicht zur Version des Manifests.");
        if (package.Sha1 is { } sha1 && (sha1.Length != 40 || !sha1.All(Uri.IsHexDigit)))
            throw new UpdateException("Velopack-Prüfsumme (SHA-1) ist ungültig.");
    }

    public static void CheckAsset(ReleaseAsset asset)
    {
        if (!Uri.TryCreate(asset.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new UpdateException("Paket-URL ist kein HTTPS-Link.");
        if (!AllowedHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
            throw new UpdateException($"Paket-Host „{uri.Host}“ ist nicht erlaubt.");
        if (asset.Sha256.Length != 64 || !asset.Sha256.All(Uri.IsHexDigit))
            throw new UpdateException("Paket-Prüfsumme fehlt oder ist ungültig.");
        if (asset.Size <= 0 || asset.Size > 2L * 1024 * 1024 * 1024)
            throw new UpdateException("Paketgröße ist ungültig.");
        var name = asset.FileName;
        if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name) || name.Contains("..") || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new UpdateException("Paket-Dateiname ist ungültig.");
    }
}

/// <summary>Prüfungen des Release-Werkzeugs, bevor ein Manifest signiert wird.</summary>
public static class ReleaseProvenance
{
    /// <summary>
    /// Herkunftsangaben müssen vollständig und wohlgeformt sein, und alle Paket-Adressen müssen auf das
    /// Release genau dieses Repositorys und dieser Version zeigen.
    /// </summary>
    public static void CheckSource(ReleaseManifest manifest)
    {
        var s = manifest.Source ?? throw new UpdateException("Das Manifest enthält keine Herkunft (Repository, Commit, CI-Lauf).");
        if (!System.Text.RegularExpressions.Regex.IsMatch(s.Repository, "^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$"))
            throw new UpdateException("Herkunft: Repository ist ungültig.");
        if (!System.Text.RegularExpressions.Regex.IsMatch(s.Commit, "^[0-9a-f]{40}$"))
            throw new UpdateException("Herkunft: Commit ist kein vollständiger Hash.");
        if (s.RunId <= 0) throw new UpdateException("Herkunft: CI-Lauf fehlt.");
        var prefix = $"https://github.com/{s.Repository}/releases/download/v{manifest.Version}/";
        var urls = manifest.Assets.Select(a => a.Url).Concat(manifest.Velopack?.Select(p => p.Url) ?? []);
        if (urls.FirstOrDefault(u => !u.StartsWith(prefix, StringComparison.Ordinal)) is { } bad)
            throw new UpdateException($"Paket-Adresse gehört nicht zum Release v{manifest.Version} von {s.Repository}: {bad}");
    }
}

/// <summary>Herkunft eines Releases (siehe <see cref="ReleaseManifest.Source"/>).</summary>
public sealed class ReleaseSource
{
    /// <summary>„besitzer/name“ auf GitHub.</summary>
    public string Repository { get; set; } = "";

    /// <summary>Vollständiger Commit-Hash (40 Hex-Zeichen), auf den der Tag zeigt.</summary>
    public string Commit { get; set; } = "";

    /// <summary>ID des GitHub-Actions-Laufs, der die Pakete gebaut hat.</summary>
    public long RunId { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ReleaseManifest))]
internal sealed partial class ReleaseJsonContext : JsonSerializerContext;
