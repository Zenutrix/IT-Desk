using ITDesk.Core.Updates;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.Sources;

namespace ITDesk.App.Services;

/// <summary>
/// Velopack-Anbindung (Installation pro Benutzer, Delta-Updates, Rückfall). Velopack bekommt <b>nie</b> eine Adresse:
/// Die einzige Quelle ist <see cref="SignedManifestSource"/>, die ausschließlich Pakete aus dem bereits geprüften,
/// signierten Manifest liefert und jedes gegen Größe und SHA-256 prüft. Maßgeblich bleibt damit die eigene Signatur.
/// </summary>
internal static class VelopackUpdates
{
    private static readonly string HealthPath = Path.Combine(UpdateService.UpdateDirectory, "health.json");
    private static readonly string RollbackDirectory = Path.Combine(UpdateService.UpdateDirectory, "rollback");

    /// <summary>Ganz am Anfang von <c>Main</c>: Velopack-Hooks (Installieren/Deinstallieren) und ggf. Rückfall.</summary>
    public static void Startup()
    {
        try
        {
            // Kein automatisches Installieren beim Start: installiert wird nur über UpdateService (geprüft, beim Beenden).
            VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
        }
        catch (Exception)
        {
            // Ohne Velopack (Entwicklung, portable Kopie) normal weiter.
        }

        try
        {
            if (!IsInstalled) return;
            var health = UpdateHealth.Load(HealthPath);
            var action = health.OnStartup(UpdateService.Current);
            if (action == UpdateHealth.StartupAction.RollBack && RollBack(health)) return;
            health.Save(HealthPath);
        }
        catch (Exception)
        {
            // Rückfall ist eine Absicherung; Fehler dürfen den Start nie verhindern.
        }
    }

    /// <summary>Als Velopack-Installation gestartet (sonst: Entwicklung oder portable Kopie).</summary>
    public static bool IsInstalled
    {
        get
        {
            try { return VelopackLocator.IsCurrentSet && VelopackLocator.Current is { IsPortable: false, CurrentlyInstalledVersion: not null }; }
            catch (Exception) { return false; }
        }
    }

    /// <summary>Velopack-Pakete dieser Plattform im Manifest vorhanden und als Installation gestartet.</summary>
    public static bool CanUse(ReleaseManifest manifest) => IsInstalled && manifest.VelopackFor(ReleaseManifest.CurrentPlatform()).Count > 0;

    /// <summary>Diese Version wurde zurückgerollt bzw. ließ sich nicht installieren und wird nicht erneut angeboten.</summary>
    public static bool IsSkipped(AppVersion version)
    {
        try { return UpdateHealth.Load(HealthPath).IsSkipped(version); }
        catch (Exception) { return false; }
    }

    /// <summary>Laufende Version hat sich bewährt (stabil gestartet oder sauber beendet).</summary>
    public static void MarkHealthy()
    {
        try
        {
            if (!IsInstalled) return;
            var health = UpdateHealth.Load(HealthPath);
            if (!health.MarkHealthy(UpdateService.Current)) return;
            health.Save(HealthPath);
            if (Directory.Exists(RollbackDirectory)) Directory.Delete(RollbackDirectory, recursive: true);
        }
        catch (Exception)
        {
            // nicht kritisch
        }
    }

    /// <summary>
    /// Update über Velopack laden: Delta-Paket, wenn es auf die installierte Version passt, sonst Vollpaket. Vorher wird das
    /// Vollpaket der laufenden Version für einen Rückfall gesichert.
    /// </summary>
    public static async Task<VelopackAsset> DownloadAsync(ReleaseValidator.Result release, HttpClient http, IProgress<double>? progress, CancellationToken ct)
    {
        var packages = release.Manifest.VelopackFor(ReleaseManifest.CurrentPlatform());
        var manager = new UpdateManager(new SignedManifestSource(packages, http), new UpdateOptions());
        if (!manager.IsInstalled) throw new UpdateException("IT-Desk ist nicht über den Installer installiert.");

        BackUpCurrentPackage();
        var info = await manager.CheckForUpdatesAsync()
            ?? throw new UpdateException("Das Velopack-Paket passt nicht zur installierten Version.");
        if (!AppVersion.TryParse(info.TargetFullRelease.Version.ToString(), out var target) || target != release.Version || info.IsDowngrade)
            throw new UpdateException("Das Velopack-Paket gehört nicht zum geprüften Release.");

        await manager.DownloadUpdatesAsync(info, p => progress?.Report(p), ct);
        return info.TargetFullRelease;
    }

    /// <summary>Beim Beenden: Rückfall vormerken und Velopack nach Programmende installieren lassen (ohne Neustart).</summary>
    public static void ApplyOnExit(VelopackAsset target, AppVersion version)
    {
        var health = UpdateHealth.Load(HealthPath);
        var backup = Directory.Exists(RollbackDirectory)
            ? Directory.GetFiles(RollbackDirectory, "*-full.nupkg").Select(Path.GetFileName).FirstOrDefault()
            : null;
        health.BeginUpdate(UpdateService.Current, version, backup);
        health.Save(HealthPath);

        var manager = new UpdateManager(new SignedManifestSource([], null), new UpdateOptions());
        manager.WaitExitThenApplyUpdates(target, silent: true, restart: false);
    }

    /// <summary>Vollpaket der laufenden Version sichern (Velopack räumt es nach dem Download weg).</summary>
    private static void BackUpCurrentPackage()
    {
        try
        {
            var locator = VelopackLocator.Current;
            if (locator.GetLatestLocalFullPackage() is not { } current) return;
            if (locator.PackagesDir is not { } dir) return;
            var source = Path.Combine(dir, current.FileName);
            if (!File.Exists(source)) return;
            if (Directory.Exists(RollbackDirectory)) Directory.Delete(RollbackDirectory, recursive: true);
            Directory.CreateDirectory(RollbackDirectory);
            File.Copy(source, Path.Combine(RollbackDirectory, Path.GetFileName(source)));
        }
        catch (Exception)
        {
            // Ohne Sicherung gibt es keinen Rückfall, das Update selbst funktioniert trotzdem.
        }
    }

    /// <summary>Auf die gesicherte Vorversion zurücksetzen und neu starten. false = nicht möglich.</summary>
    private static bool RollBack(UpdateHealth health)
    {
        var file = Path.Combine(RollbackDirectory, health.PreviousPackage!);
        if (!File.Exists(file)) return false;

        health.OnRollBack();
        health.Save(HealthPath);

        // Das Paket stammt aus der eigenen, zuvor geprüften Installation (kein Download).
        var asset = VelopackAsset.FromNupkgGenerateChecksumAsync(file).GetAwaiter().GetResult();
        var manager = new UpdateManager(new LocalPackageSource(asset, file), new UpdateOptions { AllowVersionDowngrade = true });
        var info = manager.CheckForUpdates();
        if (info is null || !info.IsDowngrade) return false;
        manager.DownloadUpdates(info);
        manager.ApplyUpdatesAndRestart(info.TargetFullRelease);
        return true;
    }
}

/// <summary>Rückfall-Quelle: genau ein lokal gesichertes Vollpaket.</summary>
internal sealed class LocalPackageSource(VelopackAsset asset, string path) : IUpdateSource
{
    public Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel, Guid? stagingId = null, VelopackAsset? latestLocalRelease = null) =>
        Task.FromResult(new VelopackAssetFeed { Assets = [asset] });

    public Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile, Action<int> progress, CancellationToken cancelToken = default)
    {
        File.Copy(path, localFile, overwrite: true);
        progress(100);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Update-Quelle für Velopack aus dem signierten Manifest. Liefert nur die dort aufgeführten Pakete und lädt jedes von der
/// geprüften HTTPS-Adresse; Größe und SHA-256 müssen exakt zum Manifest passen.
/// </summary>
internal sealed class SignedManifestSource(IReadOnlyList<VelopackPackage> packages, HttpClient? http) : IUpdateSource
{
    public Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel, Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
    {
        var assets = packages
            .Where(p => appId is null || string.Equals(p.PackageId, appId, StringComparison.OrdinalIgnoreCase))
            .Select(p => new VelopackAsset
            {
                PackageId = p.PackageId,
                Version = SemanticVersion.Parse(p.Version),
                Type = p.Type == VelopackPackage.TypeDelta ? VelopackAssetType.Delta : VelopackAssetType.Full,
                FileName = p.FileName,
                SHA256 = p.Sha256.ToUpperInvariant(),
                SHA1 = p.Sha1?.ToUpperInvariant() ?? "",
                Size = p.Size,
            })
            .ToArray();
        return Task.FromResult(new VelopackAssetFeed { Assets = assets });
    }

    public async Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile, Action<int> progress, CancellationToken cancelToken = default)
    {
        var package = packages.FirstOrDefault(p => p.FileName == releaseEntry.FileName)
            ?? throw new UpdateException($"Paket „{releaseEntry.FileName}“ steht nicht im signierten Manifest.");
        if (http is null) throw new UpdateException("Kein Download möglich.");
        var asset = package.AsAsset();
        ReleaseValidator.CheckAsset(asset);

        try
        {
            using (var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, cancelToken))
            {
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(cancelToken);
                await using var output = new FileStream(localFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                var buffer = new byte[81920];
                long total = 0;
                int n;
                while ((n = await input.ReadAsync(buffer, cancelToken)) > 0)
                {
                    total += n;
                    if (total > asset.Size) throw new UpdateException("Das Paket ist größer als im Manifest angegeben.");
                    await output.WriteAsync(buffer.AsMemory(0, n), cancelToken);
                    progress((int)(total * 100 / asset.Size));
                }
            }
            await using var check = File.OpenRead(localFile);
            if (!asset.Matches(check)) throw new UpdateException("Die Prüfsumme des Pakets stimmt nicht – Download verworfen.");
        }
        catch
        {
            try { File.Delete(localFile); } catch (Exception) { /* egal */ }
            throw;
        }
    }
}
