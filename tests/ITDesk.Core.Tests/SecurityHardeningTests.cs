using ITDesk.Core.Updates;
using ITDesk.Crypto;
using Xunit;

namespace ITDesk.Core.Tests;

/// <summary>Schlüsselkette, Bestätigung öffentlicher Schlüssel, abgeleitetes DB-Login und Release-Herkunft.</summary>
public class SecurityHardeningTests
{
    // ───────────── Bestätigung öffentlicher Schlüssel ─────────────

    [Fact]
    public void Entfernter_Benutzer_kann_keine_Bestaetigung_faelschen()
    {
        using var anna = AdminSigningTests.NewSigner();
        using var mallory = AdminSigningTests.NewSigner();
        var roster = AdminLog.Verify([AdminLog.CreateFirst("anna", anna)], null)!.Current;
        var bertKey = TeamCrypto.CreateUserKeys("Bert-Passwort-1", 8 * 1024, 1).PublicKey;
        var otherKey = TeamCrypto.CreateUserKeys("Eve-Passwort-1", 8 * 1024, 1).PublicKey;

        var proof = UserKeyProof.Sign(anna, "bert", bertKey);
        Assert.True(UserKeyProof.Check(roster, "anna", proof, "bert", bertKey));
        Assert.True(UserKeyProof.Check(roster, "anna", proof, "BERT", bertKey));
        Assert.False(UserKeyProof.Check(roster, "anna", proof, "bert", otherKey));   // Schlüssel getauscht
        Assert.False(UserKeyProof.Check(roster, "anna", proof, "eve", bertKey));     // Bestätigung umgehängt
        Assert.False(UserKeyProof.Check(roster, "anna", null, "bert", bertKey));
        Assert.False(UserKeyProof.Check(roster, null, proof, "bert", bertKey));

        // Selbst gemacht von jemandem, der nicht Administrator ist (z. B. entfernter Benutzer mit altem Team-Schlüssel).
        var forged = UserKeyProof.Sign(mallory, "mallory", otherKey);
        Assert.False(UserKeyProof.Check(roster, "mallory", forged, "mallory", otherKey));
        Assert.False(UserKeyProof.Check(roster, "anna", forged, "mallory", otherKey));
    }

    // ───────────── Schlüsselkette ─────────────

    /// <summary>
    /// anna richtet ein (Log 1, Glied 1), nimmt bert auf (Log 2), wechselt (Glied 2), bert wechselt (Glied 3),
    /// anna entfernt bert (Log 3).
    /// </summary>
    private sealed class Story : IDisposable
    {
        public readonly UserPrivateKey Anna = AdminSigningTests.NewSigner();
        public readonly UserPrivateKey Bert = AdminSigningTests.NewSigner();
        public readonly List<AdminLogEntry> Log = [];
        public readonly List<KeyChainLink> Chain = [];
        public readonly List<Vault> Keys = [Vault.CreateTeam(), Vault.CreateTeam(), Vault.CreateTeam()];

        public Story()
        {
            Log.Add(AdminLog.CreateFirst("anna", Anna));
            Chain.Add(KeyChain.Create(1, Keys[0], History.Current, "anna", Anna));
            Log.Add(AdminLog.Append(History.Current, AdminAction.Add, "bert", Bert.SigningPublicKey, "anna", Anna));
            Chain.Add(KeyChain.Create(2, Keys[1], History.Current, "anna", Anna));
            Chain.Add(KeyChain.Create(3, Keys[2], History.Current, "bert", Bert));
            Log.Add(AdminLog.Append(History.Current, AdminAction.Remove, "bert", null, "anna", Anna));
        }

        public AdminHistory History => AdminLog.Verify(Log, null)!;

        public void Dispose()
        {
            Anna.Dispose();
            Bert.Dispose();
            foreach (var k in Keys) k.Dispose();
        }
    }

    [Fact]
    public void Kette_ueber_mehrere_Wechsel_und_spaeter_entfernten_Admin()
    {
        using var s = new Story();
        // Rechner kannte Glied 1 und Log-Stand 1 und war bei allem anderen offline.
        var verified = KeyChain.Verify(s.Chain, s.History, (1, KeyChain.Hash(s.Chain[0])), 1, 3, s.Keys[2]);
        Assert.NotNull(verified);
        Assert.Equal(3, verified.Generation);

        // Erste Anmeldung: nur das aktuelle Glied.
        Assert.NotNull(KeyChain.Verify(s.Chain, s.History, null, 0, 3, s.Keys[2]));
        // Gleiche Generation wie gemerkt.
        Assert.NotNull(KeyChain.Verify(s.Chain, s.History, (3, KeyChain.Hash(s.Chain[2])), 3, 3, s.Keys[2]));
        Assert.True(KeyChain.Matches(s.Chain[1], s.Keys[1]));
        Assert.False(KeyChain.Matches(s.Chain[1], s.Keys[2]));
    }

    [Fact]
    public void Rueckdatiertes_Glied_eines_entfernten_Admins_faellt_auf()
    {
        using var s = new Story();
        using var evil = Vault.CreateTeam();
        // bert ist bei Log-Stand 3 entfernt; er unterschreibt Generation 4 mit dem Stand 2, in dem er noch Admin war.
        var forged = KeyChain.Create(4, evil, s.History.At(2), "bert", s.Bert);
        var head = (3, KeyChain.Hash(s.Chain[2]));
        Assert.Null(KeyChain.Verify([.. s.Chain, forged], s.History, head, 3, 4, evil));
        // Ein Rechner, der die Entfernung noch nicht gesehen hatte (Stand 2), fällt darauf herein – dokumentierte Grenze.
        Assert.NotNull(KeyChain.Verify([.. s.Chain, forged], s.History, head, 2, 4, evil));
        // Ohne Rückdatierung: bert ist im aktuellen Stand kein Admin.
        Assert.Throws<InvalidOperationException>(() => KeyChain.Create(4, evil, s.History.Current, "bert", s.Bert));
    }

    [Fact]
    public void Glied_eines_Nicht_Admins_oder_mit_Luecke_faellt_auf()
    {
        using var s = new Story();
        using var carol = AdminSigningTests.NewSigner();
        using var evil = Vault.CreateTeam();
        var head = (1, KeyChain.Hash(s.Chain[0]));

        // Von jemandem signiert, der nie Admin war (Name eines Admins vorgeschoben).
        var good = KeyChain.Create(4, evil, s.History.Current, "anna", s.Anna);
        var byCarol = good with { Signature = carol.Sign(new byte[8]) };
        Assert.Null(KeyChain.Verify([.. s.Chain, byCarol], s.History, head, 1, 4, evil));
        Assert.NotNull(KeyChain.Verify([.. s.Chain, good], s.History, head, 1, 4, evil));

        Assert.Null(KeyChain.Verify([s.Chain[0], s.Chain[2]], s.History, head, 1, 3, s.Keys[2]));      // Lücke
        Assert.Null(KeyChain.Verify(s.Chain, s.History, head, 1, 3, evil));                             // fremder Schlüssel am Ende
        Assert.Null(KeyChain.Verify(s.Chain, s.History, (1, new byte[32]), 1, 3, s.Keys[2]));           // gemerktes Glied verändert
        Assert.Null(KeyChain.Verify(s.Chain, s.History, (3, KeyChain.Hash(s.Chain[2])), 3, 2, s.Keys[1])); // zurück auf ältere Generation
        var tampered = s.Chain[1] with { Commitment = [.. s.Chain[1].Commitment.Select((b, i) => i == 0 ? (byte)(b ^ 1) : b)] };
        Assert.Null(KeyChain.Verify([s.Chain[0], tampered, s.Chain[2]], s.History, head, 1, 3, s.Keys[2]));
        var future = s.Chain[2] with { AdminSeq = 9 };                                                  // Stand, den es nicht gibt
        Assert.Null(KeyChain.Verify([s.Chain[0], s.Chain[1], future], s.History, head, 1, 3, s.Keys[2]));
    }

    // ───────────── Datenbank-Login ─────────────

    [Fact]
    public void Login_Passwort_bleibt_fuer_immer_gleich()
    {
        // Known-Answer-Test mit den echten Kosten: Ändert sich irgendetwas an der Ableitung (Präfix, Domäne, Salt,
        // Argon2-Werte, Kodierung), passen die Logins aller Konten nicht mehr. Dann schlägt dieser Test fehl.
        Assert.Equal("Itd1-6aEvEAOYqhdDmtQwTiS8brsaIHyoci34qUqJ6n40tFE", DbCredential.Derive("Mein-Passwort-1", "anna"));
    }

    [Fact]
    public void Login_Passwort_ist_abgeleitet_und_verraet_das_Passwort_nicht()
    {
        var a = DbCredential.Derive("Mein-Passwort-1", "anna", 8 * 1024, 1);
        Assert.Equal(a, DbCredential.Derive("Mein-Passwort-1", "anna", 8 * 1024, 1));
        Assert.NotEqual(a, DbCredential.Derive("Mein-Passwort-1", "bert", 8 * 1024, 1));
        Assert.NotEqual(a, DbCredential.Derive("Mein-Passwort-2", "anna", 8 * 1024, 1));
        Assert.StartsWith("Itd1-", a);
        Assert.DoesNotContain("Mein-Passwort", a);
        Assert.All(a, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
    }

    // ───────────── Release-Herkunft ─────────────

    private static ReleaseManifest Manifest(ReleaseSource? source, string url = "https://github.com/Zenutrix/IT-Desk/releases/download/v0.2.0/ITDesk-0.2.0-win-x64.zip") => new()
    {
        Version = "0.2.0",
        Source = source,
        Assets = [new ReleaseAsset { Platform = "win-x64", FileName = "ITDesk-0.2.0-win-x64.zip", Url = url, Size = 1, Sha256 = new string('a', 64) }],
    };

    private static ReleaseSource Source() => new() { Repository = "Zenutrix/IT-Desk", Commit = new string('0', 39) + "1", RunId = 42 };

    [Fact]
    public void Herkunft_wird_vor_dem_Signieren_geprueft()
    {
        ReleaseProvenance.CheckSource(Manifest(Source()));

        Assert.Throws<UpdateException>(() => ReleaseProvenance.CheckSource(Manifest(null)));
        var s = Source();
        s.Commit = "abc";
        Assert.Throws<UpdateException>(() => ReleaseProvenance.CheckSource(Manifest(s)));
        s = Source();
        s.RunId = 0;
        Assert.Throws<UpdateException>(() => ReleaseProvenance.CheckSource(Manifest(s)));
        s = Source();
        s.Repository = "evil repo";
        Assert.Throws<UpdateException>(() => ReleaseProvenance.CheckSource(Manifest(s)));

        // Paket aus einem anderen Release oder Repository.
        Assert.Throws<UpdateException>(() => ReleaseProvenance.CheckSource(
            Manifest(Source(), "https://github.com/Zenutrix/IT-Desk/releases/download/v0.1.9/ITDesk-0.2.0-win-x64.zip")));
        Assert.Throws<UpdateException>(() => ReleaseProvenance.CheckSource(
            Manifest(Source(), "https://github.com/someone/IT-Desk/releases/download/v0.2.0/ITDesk-0.2.0-win-x64.zip")));
    }

    // ───────────── Manifest-Feld bleibt beim Lesen erhalten ─────────────

    [Fact]
    public void Herkunft_uebersteht_Serialisierung()
    {
        var parsed = ReleaseManifest.Parse(Manifest(Source()).ToJson());
        Assert.Equal("Zenutrix/IT-Desk", parsed.Source!.Repository);
        Assert.Equal(42, parsed.Source.RunId);
    }
}
