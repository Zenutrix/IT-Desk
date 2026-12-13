using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using ITDesk.Core.Updates;
using ITDesk.Crypto;

namespace ITDesk.App.Services;

/// <summary>Vom Administrator vorgegebene Update-Richtlinie (<c>%ProgramData%\IT-Desk\policy.json</c>, nur lesbar für Benutzer).</summary>
public sealed class UpdatePolicy
{
    /// <summary>Automatische Updates abschalten (z. B. Verteilung per Intune/GPO).</summary>
    public bool UpdatesDisabled { get; set; }

    /// <summary>Kanal fest vorgeben („stable“ oder „beta“).</summary>
    public string? Channel { get; set; }

    /// <summary>Höchstens auf diese Version aktualisieren.</summary>
    public string? PinnedVersion { get; set; }

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "IT-Desk", "policy.json");

    public static UpdatePolicy Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize(File.ReadAllText(FilePath), UpdateJsonContext.Default.UpdatePolicy) ?? new();
        }
        catch (Exception)
        {
            // Defekte Richtlinie: sicherheitshalber keine automatischen Updates.
            return new UpdatePolicy { UpdatesDisabled = true };
        }
        return new();
    }
}

/// <summary>Update-Einstellungen des Benutzers (in settings.json).</summary>
public sealed class UpdateSettings
{
    public bool AutoCheck { get; set; } = true;
    public string Channel { get; set; } = "stable";
    public DateTimeOffset? LastCheck { get; set; }

    /// <summary>Für diese Version wurde der Hinweis „Update bereit“ schon gezeigt (nicht bei jeder Prüfung erneut).</summary>
    public string? NotifiedVersion { get; set; }

    /// <summary>Neuerungen des geladenen Updates: nach der Installation einmal „Neu in Version …“ zeigen.</summary>
    public string? WhatsNewVersion { get; set; }
    public List<string>? WhatsNewNotes { get; set; }
}

/// <summary>Bereit zur Installation: geprüftes Paket auf der Platte.</summary>
public sealed record StagedUpdate(AppVersion Version, string PackagePath, AssetKind Kind, IReadOnlyList<string> Notes, Velopack.VelopackAsset? Velopack = null)
{
    /// <summary>Wird beim Beenden ohne Rückfragen installiert (Velopack, MSI, Installer); sonst nur im Explorer gezeigt.</summary>
    public bool InstallsOnExit => Velopack is not null || Kind is AssetKind.Msi or AssetKind.Installer;
}

/// <summary>
/// Sucht nach Updates, lädt sie herunter und prüft sie (Signatur des Manifests, SHA-256 des Pakets, kein Downgrade).
/// Installiert wird erst beim Beenden – nie während Sitzungen laufen (siehe docs/UPDATES.md).
/// </summary>
public sealed class UpdateService
{
    /// <summary>
    /// Öffentlicher Ed25519-Schlüssel für Release-Manifeste (Base64). Erzeugen mit
    /// <c>dotnet run --project tools/ReleaseTool -- keygen</c>; leer = Update-Prüfung deaktiviert.
    /// </summary>
    public const string PublicKey = "LHJb7NfcrQgtssnIWvpdO++RhpwSPe0VBqVD4RXECf0=";

    private const string StableBase = "https://github.com/Zenutrix/IT-Desk/releases/latest/download/";
    private const string BetaBase = "https://github.com/Zenutrix/IT-Desk/releases/download/channel-beta/";

    private static readonly HttpClient Http = CreateClient();

    public static AppVersion Current { get; } = ReadVersion();

    public static bool IsConfigured => PublicKey.Length > 0;

    public UpdatePolicy Policy { get; } = UpdatePolicy.Load();

    public StagedUpdate? Staged { get; private set; }

    /// <summary>Bei Programmende installieren.</summary>
    public bool InstallOnExit { get; set; }

    public static string UpdateDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IT-Desk", "updates");

    private static AppVersion ReadVersion()
    {
        var info = typeof(UpdateService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return AppVersion.TryParse(info, out var v) ? v : new AppVersion(0, 0, 0, "dev");
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5 };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"IT-Desk/{Current}");
        return client;
    }

    public string EffectiveChannel(UpdateSettings s) => Policy.Channel is "stable" or "beta" ? Policy.Channel : s.Channel == "beta" ? "beta" : "stable";

    /// <summary>Neueres Release suchen; null = aktuell.</summary>
    public async Task<ReleaseValidator.Result?> CheckAsync(UpdateSettings settings, CancellationToken ct = default)
    {
        if (!IsConfigured) throw new UpdateException("Die Update-Prüfung ist in diesem Build nicht eingerichtet (kein Signaturschlüssel).");
        if (Policy.UpdatesDisabled) throw new UpdateException("Updates werden von der IT zentral verteilt (Richtlinie).");

        var channel = EffectiveChannel(settings);
        var baseUrl = channel == "beta" ? BetaBase : StableBase;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));

        var manifest = await GetLimitedAsync(baseUrl + ReleaseManifest.FileName, ReleaseValidator.MaxManifestBytes, cts.Token);
        var signature = await GetLimitedAsync(baseUrl + ReleaseManifest.SignatureFileName, 1024, cts.Token);
        AppVersion? pinned = AppVersion.TryParse(Policy.PinnedVersion, out var pin) ? pin : null;

        settings.LastCheck = DateTimeOffset.UtcNow;
        var result = ReleaseValidator.Validate(manifest, signature, (d, s) => UpdateSigning.Verify(PublicKey, d, s),
            Current, channel, ReleaseManifest.CurrentPlatform(), pinned);
        // Zurückgerollte Version nicht erneut anbieten (erst die nächste).
        return result is not null && VelopackUpdates.IsSkipped(result.Version) ? null : result;
    }

    private static async Task<byte[]> GetLimitedAsync(string url, int maxBytes, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new UpdateException("Kein Release gefunden.");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maxBytes) throw new UpdateException("Antwort des Update-Servers ist zu groß.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + n > maxBytes) throw new UpdateException("Antwort des Update-Servers ist zu groß.");
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>Paket herunterladen und gegen Größe + SHA-256 prüfen. Ungeprüfte Dateien werden gelöscht.</summary>
    public async Task<StagedUpdate> DownloadAsync(ReleaseValidator.Result release, IProgress<double>? progress, CancellationToken ct)
    {
        // Installiert per Velopack: Delta-/Vollpaket aus dem signierten Manifest, Rückfall möglich.
        if (VelopackUpdates.CanUse(release.Manifest))
        {
            var velopackTarget = await VelopackUpdates.DownloadAsync(release, Http, progress, ct);
            return Staged = new StagedUpdate(release.Version, velopackTarget.FileName, AssetKind.Installer, release.Manifest.Notes, velopackTarget);
        }

        var asset = release.Asset ?? throw new UpdateException($"Für diese Plattform ({ReleaseManifest.CurrentPlatform()}) gibt es kein Paket.");
        ReleaseValidator.CheckAsset(asset);

        var dir = Path.Combine(UpdateDirectory, release.Version.ToString());
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, asset.FileName);
        var part = target + ".part";

        // Bereits vollständig und geprüft vorhanden?
        if (File.Exists(target))
        {
            await using var existing = File.OpenRead(target);
            if (asset.Matches(existing)) return Staged = new StagedUpdate(release.Version, target, asset.Kind, release.Manifest.Notes);
        }

        try
        {
            using (var response = await Http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                await using var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                var buffer = new byte[81920];
                long total = 0;
                int n;
                while ((n = await input.ReadAsync(buffer, ct)) > 0)
                {
                    total += n;
                    if (total > asset.Size) throw new UpdateException("Das Paket ist größer als im Manifest angegeben.");
                    await output.WriteAsync(buffer.AsMemory(0, n), ct);
                    progress?.Report(total * 100.0 / asset.Size);
                }
            }

            await using (var check = File.OpenRead(part))
                if (!asset.Matches(check)) throw new UpdateException("Die Prüfsumme des Pakets stimmt nicht – Download verworfen.");

            File.Move(part, target, overwrite: true);
        }
        catch
        {
            TryDelete(part);
            throw;
        }

        return Staged = new StagedUpdate(release.Version, target, asset.Kind, release.Manifest.Notes);
    }

    /// <summary>
    /// Beim Beenden aufrufen: startet die Installation des geprüften Pakets. MSI läuft mit Fortschrittsanzeige ohne Rückfragen,
    /// andere Pakete werden im Explorer/Finder gezeigt.
    /// </summary>
    public void ApplyOnExit()
    {
        if (!InstallOnExit || Staged is not { } s) return;
        if (s.Velopack is { } velopack)
        {
            try { VelopackUpdates.ApplyOnExit(velopack, s.Version); }
            catch (Exception) { /* beim nächsten Start erneut anstoßen */ }
            return;
        }
        if (!File.Exists(s.PackagePath)) return;
        try
        {
            ProcessStartInfo psi;
            switch (s.Kind)
            {
                case AssetKind.Msi when OperatingSystem.IsWindows():
                    psi = new ProcessStartInfo("msiexec.exe") { UseShellExecute = false };
                    psi.ArgumentList.Add("/i");
                    psi.ArgumentList.Add(s.PackagePath);
                    psi.ArgumentList.Add("/passive");
                    psi.ArgumentList.Add("/norestart");
                    break;
                case AssetKind.Installer:
                    psi = new ProcessStartInfo(s.PackagePath) { UseShellExecute = true };
                    break;
                default:
                    psi = OperatingSystem.IsWindows()
                        ? new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select," + s.PackagePath } }
                        : new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { ArgumentList = { Path.GetDirectoryName(s.PackagePath)! } };
                    break;
            }
            Process.Start(psi);
        }
        catch (Exception)
        {
            // Installation lässt sich beim nächsten Start erneut anstoßen.
        }
    }

    /// <summary>Alte Downloads entfernen (alles, was nicht neuer als die laufende Version ist).</summary>
    public static void CleanUp()
    {
        try
        {
            if (!Directory.Exists(UpdateDirectory)) return;
            foreach (var dir in Directory.GetDirectories(UpdateDirectory))
                if (!AppVersion.TryParse(Path.GetFileName(dir), out var v) || v <= Current)
                    Directory.Delete(dir, recursive: true);
        }
        catch (Exception)
        {
            // Aufräumen ist nicht kritisch.
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { /* egal */ }
    }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(UpdatePolicy))]
internal sealed partial class UpdateJsonContext : JsonSerializerContext;
