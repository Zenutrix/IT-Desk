using System.Text;
using ITDesk.Core.Updates;
using ITDesk.Crypto;

namespace ITDesk.Core.Tests;

/// <summary>Velopack-Einträge im signierten Manifest und Rückfall-Logik nach Updates.</summary>
public class VelopackUpdateTests
{
    private const string Base = "https://github.com/Zenutrix/IT-Desk/releases/download/v0.3.0/";

    private static VelopackPackage Package(string type = VelopackPackage.TypeFull, string version = "0.3.0", string url = Base + "ITDesk-0.3.0-full.nupkg") => new()
    {
        Platform = "win-x64", PackageId = "ITDesk", Version = version, Type = type,
        FileName = url[(url.LastIndexOf('/') + 1)..], Url = url, Size = 100, Sha256 = new string('b', 64), Sha1 = new string('c', 40),
    };

    private static ReleaseManifest Manifest(params VelopackPackage[] packages) => new()
    {
        Version = "0.3.0",
        Assets = [new ReleaseAsset { Platform = "win-x64", Kind = AssetKind.Installer, FileName = "ITDesk-0.3.0-win-x64-Setup.exe", Url = Base + "ITDesk-0.3.0-win-x64-Setup.exe", Size = 5, Sha256 = new string('a', 64) }],
        Velopack = [.. packages],
    };

    private static ReleaseValidator.Result? Validate(ReleaseManifest m)
    {
        var (priv, pub) = UpdateSigning.GenerateKeyPair();
        var json = m.ToJson();
        var sig = Encoding.ASCII.GetBytes(Convert.ToBase64String(UpdateSigning.Sign(priv, json)));
        return ReleaseValidator.Validate(json, sig, (d, s) => UpdateSigning.Verify(pub, d, s), AppVersion.Parse("0.2.0"), "stable", "win-x64");
    }

    [Fact]
    public void Signed_velopack_packages_are_accepted()
    {
        var r = Validate(Manifest(Package(), Package(VelopackPackage.TypeDelta, url: Base + "ITDesk-0.3.0-delta.nupkg")));
        Assert.NotNull(r);
        Assert.Equal(2, r!.Manifest.VelopackFor("win-x64").Count);
        Assert.Empty(r.Manifest.VelopackFor("linux-x64"));
        // Ältere Versionen nutzen weiterhin den Installer aus „assets“.
        Assert.Equal(AssetKind.Installer, r.Asset!.Kind);
    }

    [Theory]
    [InlineData("http://github.com/x/ITDesk-0.3.0-full.nupkg")]
    [InlineData("https://evil.example/ITDesk-0.3.0-full.nupkg")]
    public void Velopack_package_from_foreign_or_plain_url_is_rejected(string url) =>
        Assert.Throws<UpdateException>(() => Validate(Manifest(Package(url: url))));

    [Fact]
    public void Velopack_package_of_other_version_is_rejected() =>
        Assert.Throws<UpdateException>(() => Validate(Manifest(Package(version: "0.2.5"))));

    [Fact]
    public void Unknown_velopack_type_is_rejected() =>
        Assert.Throws<UpdateException>(() => Validate(Manifest(Package(type: "Portable"))));

    [Fact]
    public void Manifest_with_velopack_still_parses_for_clients_that_ignore_it()
    {
        // Ältere Programmversionen kennen „velopack“ nicht: unbekannte Felder werden ignoriert, „assets“ bleibt nutzbar.
        var json = Encoding.UTF8.GetString(Manifest(Package()).ToJson());
        Assert.Contains("\"velopack\"", json);
        var renamed = json.Replace("\"velopack\"", "\"someFutureField\"");
        var parsed = ReleaseManifest.Parse(Encoding.UTF8.GetBytes(renamed));
        Assert.Single(parsed.Assets);
        Assert.Null(parsed.Velopack);
    }

    [Fact]
    public void Manifest_without_velopack_omits_the_field()
    {
        var m = Manifest();
        m.Velopack = null;
        Assert.DoesNotContain("velopack", Encoding.UTF8.GetString(m.ToJson()));
    }

    // ───────────── Rückfall ─────────────

    private static readonly AppVersion V1 = AppVersion.Parse("1.0.0");
    private static readonly AppVersion V2 = AppVersion.Parse("1.1.0");

    [Fact]
    public void Healthy_update_clears_state()
    {
        var h = new UpdateHealth();
        h.BeginUpdate(V1, V2, "ITDesk-1.0.0-full.nupkg");
        Assert.Equal(UpdateHealth.StartupAction.None, h.OnStartup(V2));
        Assert.True(h.MarkHealthy(V2));
        Assert.Null(h.Pending);
        Assert.Equal(UpdateHealth.StartupAction.None, h.OnStartup(V2));
    }

    [Fact]
    public void Repeated_failed_starts_roll_back_and_skip_version()
    {
        var h = new UpdateHealth();
        h.BeginUpdate(V1, V2, "ITDesk-1.0.0-full.nupkg");
        for (var i = 0; i < UpdateHealth.MaxFailedStarts; i++)
            Assert.Equal(UpdateHealth.StartupAction.None, h.OnStartup(V2));
        Assert.Equal(UpdateHealth.StartupAction.RollBack, h.OnStartup(V2));

        h.OnRollBack();
        Assert.True(h.IsSkipped(V2));
        Assert.False(h.IsSkipped(AppVersion.Parse("1.2.0")));
        // Vorversion läuft wieder: kein weiterer Rückfall.
        Assert.Equal(UpdateHealth.StartupAction.None, h.OnStartup(V1));
    }

    [Fact]
    public void No_rollback_without_backup_package()
    {
        var h = new UpdateHealth();
        h.BeginUpdate(V1, V2, previousPackage: null);
        for (var i = 0; i < 5; i++)
            Assert.Equal(UpdateHealth.StartupAction.None, h.OnStartup(V2));
    }

    [Fact]
    public void Failed_install_skips_version_and_clears()
    {
        var h = new UpdateHealth();
        h.BeginUpdate(V1, V2, "ITDesk-1.0.0-full.nupkg");
        // Installation hat nicht stattgefunden, es startet weiter 1.0.0.
        Assert.Equal(UpdateHealth.StartupAction.None, h.OnStartup(V1));
        Assert.True(h.IsSkipped(V2));
        Assert.Null(h.Pending);
    }

    [Fact]
    public void State_survives_save_and_load()
    {
        var path = Path.Combine(Path.GetTempPath(), $"itdesk-health-{Guid.NewGuid():N}.json");
        try
        {
            var h = new UpdateHealth();
            h.BeginUpdate(V1, V2, "ITDesk-1.0.0-full.nupkg");
            h.OnStartup(V2);
            h.Save(path);

            var loaded = UpdateHealth.Load(path);
            Assert.Equal("1.1.0", loaded.Pending);
            Assert.Equal(1, loaded.Starts);

            File.WriteAllText(path, "{ kaputt");
            Assert.Null(UpdateHealth.Load(path).Pending);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
