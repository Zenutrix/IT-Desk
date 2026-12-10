using ITDesk.Crypto;
using Xunit;

namespace ITDesk.Core.Tests;

/// <summary>Quantensichere Hybridverfahren: X25519 + ML-KEM-768 für den Team-Schlüssel, Ed25519 + ML-DSA-65 für Signaturen.</summary>
public class PostQuantumTests
{
    private const int Mem = 8 * 1024;
    private const string Pw = "Test-Passwort-1";

    private static UserKeyMaterial NewUser() => TeamCrypto.AddSigningKey(TeamCrypto.CreateUserKeys(Pw, Mem, 1), Pw);

    private static UserKeyMaterial LegacyUser() => TeamCrypto.AddClassicSigningKey(TeamCrypto.CreateLegacyUserKeys(Pw, Mem, 1), Pw);

    private static byte[] Flip(byte[] data, int index)
    {
        var copy = data.ToArray();
        copy[index] ^= 0x01;
        return copy;
    }

    // ───────────── Hybrid-KEM ─────────────

    [Fact]
    public void Neue_Benutzer_sind_vollstaendig_quantensicher()
    {
        var m = NewUser();
        Assert.True(m.IsPostQuantum);
        Assert.Equal(1184, m.KemPublicKey!.Length);
        Assert.Equal(HybridSignature.HybridKeySize, m.SigningPublicKey!.Length);
        Assert.False(TeamCrypto.NeedsUpgrade(m));
        Assert.True(TeamCrypto.NeedsUpgrade(LegacyUser()));
    }

    [Fact]
    public void Hybrid_verpackter_Team_Schluessel_Roundtrip()
    {
        var m = NewUser();
        using var team = Vault.CreateTeam();
        var check = team.EncryptString("hallo", "p");
        var wrapped = TeamCrypto.WrapVaultFor(team, m, "anna");
        Assert.True(TeamCrypto.IsHybridWrap(wrapped));
        Assert.Equal(HybridWrapSize, wrapped.Length);

        using var key = TeamCrypto.Unlock(m, Pw);
        using var opened = key.OpenVault(wrapped, "ANNA");
        Assert.Equal("hallo", opened.DecryptString(check, "p"));

        // Klassisch verpackt (Konto vor der Umstellung) lässt sich weiterhin öffnen.
        var classic = TeamCrypto.WrapVaultFor(team, m.PublicKey, null, "anna");
        Assert.False(TeamCrypto.IsHybridWrap(classic));
        using var opened2 = key.OpenVault(classic, "anna");
        Assert.Equal("hallo", opened2.DecryptString(check, "p"));
    }

    private const int HybridWrapSize = 1 + 32 + 1088 + 24 + 32 + 16;

    [Theory]
    [InlineData(0)]            // Versionsbyte
    [InlineData(5)]            // ephemerer X25519-Schlüssel
    [InlineData(33 + 100)]     // ML-KEM-Chiffretext
    [InlineData(33 + 1087)]    // letztes Byte des ML-KEM-Chiffretexts
    [InlineData(33 + 1088 + 3)] // Nonce
    [InlineData(HybridWrapSize - 1)] // Tag
    public void Hybrid_Entpacken_mit_veraendertem_Teil_schlaegt_fehl(int index)
    {
        var m = NewUser();
        using var team = Vault.CreateTeam();
        var wrapped = TeamCrypto.WrapVaultFor(team, m, "anna");
        using var key = TeamCrypto.Unlock(m, Pw);
        Assert.Throws<InvalidDataSourceException>(() => key.OpenVault(Flip(wrapped, index), "anna"));
    }

    [Fact]
    public void Hybrid_Entpacken_mit_falschem_PQ_Schluessel_oder_Login_schlaegt_fehl()
    {
        var anna = NewUser();
        var eve = NewUser();
        using var team = Vault.CreateTeam();
        // X25519-Teil für Anna, ML-KEM-Teil für Eve: Anna kann ihn nicht öffnen (beide Teile nötig) – Eve erst recht nicht.
        var mixed = TeamCrypto.WrapVaultFor(team, anna.PublicKey, eve.KemPublicKey, "anna");
        using var annaKey = TeamCrypto.Unlock(anna, Pw);
        using var eveKey = TeamCrypto.Unlock(eve, Pw);
        Assert.Throws<InvalidDataSourceException>(() => annaKey.OpenVault(mixed, "anna"));
        Assert.Throws<InvalidDataSourceException>(() => eveKey.OpenVault(mixed, "anna"));
        // Falscher Login.
        var proper = TeamCrypto.WrapVaultFor(team, anna, "anna");
        Assert.Throws<InvalidDataSourceException>(() => annaKey.OpenVault(proper, "eve"));
        // Ohne eigenen ML-KEM-Schlüssel (altes Konto) kein hybrides Entpacken.
        var legacy = LegacyUser();
        using var legacyKey = TeamCrypto.Unlock(legacy, Pw);
        var forLegacyX = TeamCrypto.WrapVaultFor(team, legacy.PublicKey, anna.KemPublicKey, "bert");
        Assert.Throws<InvalidDataSourceException>(() => legacyKey.OpenVault(forLegacyX, "bert"));
    }

    [Fact]
    public void Ausgetauschter_ML_KEM_Schluessel_faellt_beim_Entsperren_auf()
    {
        var anna = NewUser();
        var eve = NewUser();
        var swapped = new UserKeyMaterial
        {
            PublicKey = anna.PublicKey, WrappedPrivateKey = anna.WrappedPrivateKey, Salt = anna.Salt, MemoryKiB = anna.MemoryKiB, Passes = anna.Passes,
            SigningPublicKey = anna.SigningPublicKey, WrappedSigningKey = anna.WrappedSigningKey,
            KemPublicKey = eve.KemPublicKey, WrappedKemKey = anna.WrappedKemKey,
        };
        Assert.Throws<InvalidDataSourceException>(() => TeamCrypto.Unlock(swapped, Pw));
        // Nur öffentlicher Teil ohne privaten: unvollständig.
        var half = new UserKeyMaterial
        {
            PublicKey = anna.PublicKey, WrappedPrivateKey = anna.WrappedPrivateKey, Salt = anna.Salt, MemoryKiB = anna.MemoryKiB, Passes = anna.Passes,
            KemPublicKey = anna.KemPublicKey,
        };
        Assert.Throws<InvalidDataSourceException>(() => TeamCrypto.Unlock(half, Pw));
    }

    [Fact]
    public void Bestaetigung_des_ML_KEM_Schluessels_haengt_am_Team_Schluessel()
    {
        var anna = NewUser();
        using var team = Vault.CreateTeam();
        using var other = Vault.CreateTeam();
        var attest = TeamCrypto.AttestKem(team, 3, "anna", anna.PublicKey, anna.KemPublicKey!);
        Assert.True(TeamCrypto.CheckKemAttestation(team, 3, "ANNA", anna.PublicKey, anna.KemPublicKey!, attest));
        Assert.False(TeamCrypto.CheckKemAttestation(other, 3, "anna", anna.PublicKey, anna.KemPublicKey!, attest));
        Assert.False(TeamCrypto.CheckKemAttestation(team, 4, "anna", anna.PublicKey, anna.KemPublicKey!, attest));
        Assert.False(TeamCrypto.CheckKemAttestation(team, 3, "bert", anna.PublicKey, anna.KemPublicKey!, attest));
        Assert.False(TeamCrypto.CheckKemAttestation(team, 3, "anna", anna.PublicKey, NewUser().KemPublicKey!, attest));
    }

    // ───────────── Umstieg alter Konten ─────────────

    [Fact]
    public void Altes_Konto_wird_mit_Passwort_aufgeruestet_und_behaelt_X25519_und_Ed25519()
    {
        var legacy = LegacyUser();
        Assert.Throws<WrongPasswordException>(() => TeamCrypto.UpgradeKeys(legacy, "falsch-falsch"));
        var upgraded = TeamCrypto.UpgradeKeys(legacy, Pw);
        Assert.True(upgraded.IsPostQuantum);
        Assert.Equal(legacy.PublicKey, upgraded.PublicKey);
        Assert.Equal(legacy.WrappedPrivateKey, upgraded.WrappedPrivateKey);
        Assert.Equal(legacy.SigningPublicKey, HybridSignature.Ed25519Part(upgraded.SigningPublicKey).ToArray());

        // Alter klassisch verpackter Team-Schlüssel ist nach dem Aufrüsten weiter lesbar.
        using var team = Vault.CreateTeam();
        var classic = TeamCrypto.WrapVaultFor(team, legacy, "anna");
        Assert.False(TeamCrypto.IsHybridWrap(classic));
        using var key = TeamCrypto.Unlock(upgraded, Pw);
        key.OpenVault(classic, "anna").Dispose();
        key.OpenVault(TeamCrypto.WrapVaultFor(team, upgraded, "anna"), "anna").Dispose();

        // Passwortwechsel nimmt alle Teile mit.
        var changed = TeamCrypto.ChangePassword(upgraded, Pw, "Neues-Passwort-2");
        using var key2 = TeamCrypto.Unlock(changed, "Neues-Passwort-2");
        Assert.Equal(upgraded.KemPublicKey, key2.KemPublicKey);
        Assert.True(HybridSignature.Verify(upgraded.SigningPublicKey!, "x"u8, key2.Sign("x"u8)));

        // Aufrüsten eines schon aufgerüsteten Kontos ändert nichts an den öffentlichen Schlüsseln.
        var again = TeamCrypto.UpgradeKeys(upgraded, Pw);
        Assert.Equal(upgraded.SigningPublicKey, again.SigningPublicKey);
        Assert.Equal(upgraded.KemPublicKey, again.KemPublicKey);
    }

    // ───────────── Doppelsignatur ─────────────

    [Fact]
    public void Doppelsignatur_nur_gueltig_wenn_beide_Teile_stimmen()
    {
        var m = NewUser();
        using var key = TeamCrypto.Unlock(m, Pw);
        var pub = m.SigningPublicKey!;
        var message = "Nachricht"u8.ToArray();
        var sig = key.Sign(message);
        Assert.Equal(HybridSignature.HybridSignatureSize, sig.Length);
        Assert.True(HybridSignature.Verify(pub, message, sig));
        Assert.False(HybridSignature.Verify(pub, "Nachrichx"u8, sig));

        Assert.False(HybridSignature.Verify(pub, message, Flip(sig, 10)));        // Ed25519-Teil
        Assert.False(HybridSignature.Verify(pub, message, Flip(sig, 65 + 500)));  // ML-DSA-Teil
        Assert.False(HybridSignature.Verify(pub, message, Flip(sig, 0)));         // Versionsbyte
        Assert.False(HybridSignature.Verify(Flip(pub, 40), message, sig));         // anderer ML-DSA-Schlüssel

        // Nur Ed25519-Teil (Downgrade): weder gegen den hybriden noch gegen den reinen Ed25519-Schlüssel gültig.
        var edOnly = sig.AsSpan(1, 64).ToArray();
        Assert.False(HybridSignature.Verify(pub, message, edOnly));
        Assert.False(HybridSignature.Verify(HybridSignature.Ed25519Part(pub).ToArray(), message, edOnly));
        // Ed25519-Teil mit einem fremden, gültigen ML-DSA-Teil kombiniert.
        using var other = TeamCrypto.Unlock(NewUser(), Pw);
        var foreign = other.Sign(message);
        byte[] frankenstein = [.. sig.AsSpan(0, 65), .. foreign.AsSpan(65)];
        Assert.False(HybridSignature.Verify(pub, message, frankenstein));
    }

    [Fact]
    public void Klassische_Signaturen_alter_Schluessel_bleiben_pruefbar()
    {
        var legacy = LegacyUser();
        using var key = TeamCrypto.Unlock(legacy, Pw);
        var sig = key.Sign("x"u8);
        Assert.Equal(64, sig.Length);
        Assert.True(HybridSignature.Verify(legacy.SigningPublicKey!, "x"u8, sig));
    }

    // ───────────── Bestätigungen, Log und Kette ─────────────

    [Fact]
    public void Bestaetigung_v3_bindet_ML_KEM_Schluessel_und_laesst_sich_nicht_abstreifen()
    {
        using var anna = TeamCrypto.Unlock(NewUser(), Pw);
        var roster = AdminLog.Verify([AdminLog.CreateFirst("anna", anna)], null)!.Current;
        Assert.True(roster.PostQuantum);
        var bert = NewUser();
        var proof = UserKeyProof.Sign(anna, "bert", bert.PublicKey, bert.KemPublicKey);
        Assert.True(UserKeyProof.Check(roster, "anna", proof, "bert", bert.PublicKey, bert.KemPublicKey));
        Assert.False(UserKeyProof.Check(roster, "anna", proof, "bert", bert.PublicKey));                       // ML-KEM-Teil entfernt
        Assert.False(UserKeyProof.Check(roster, "anna", proof, "bert", bert.PublicKey, NewUser().KemPublicKey)); // ausgetauscht
        // Klassische Bestätigung gilt nicht für ein Konto mit ML-KEM-Schlüssel.
        var classic = UserKeyProof.Sign(anna, "bert", bert.PublicKey);
        Assert.True(UserKeyProof.Check(roster, "anna", classic, "bert", bert.PublicKey));
        Assert.False(UserKeyProof.Check(roster, "anna", classic, "bert", bert.PublicKey, bert.KemPublicKey));
    }

    [Fact]
    public void Administrator_wechselt_im_Log_auf_hybriden_Schluessel()
    {
        var annaLegacy = LegacyUser();
        var bertLegacy = LegacyUser();
        using var anna0 = TeamCrypto.Unlock(annaLegacy, Pw);
        using var bert0 = TeamCrypto.Unlock(bertLegacy, Pw);
        var log = new List<AdminLogEntry> { AdminLog.CreateFirst("anna", anna0) };
        log.Add(AdminLog.Append(AdminLog.Verify(log, null)!.Current, AdminAction.Add, "bert", bert0.SigningPublicKey, "anna", anna0));
        var before = AdminLog.Verify(log, null)!;
        Assert.False(before.Current.PostQuantum);
        // Bestätigung von bert durch anna (klassisch, vor dem Wechsel).
        var carol = NewUser();
        var proof = UserKeyProof.Sign(anna0, "carol", carol.PublicKey);

        var annaMaterial = TeamCrypto.UpgradeKeys(annaLegacy, Pw);
        using var anna = TeamCrypto.Unlock(annaMaterial, Pw);
        // Vor dem Log-Eintrag kann anna mit dem neuen Schlüssel nichts unterschreiben.
        Assert.Throws<InvalidOperationException>(() => AdminLog.Append(before.Current, AdminAction.Remove, "bert", null, "anna", anna));
        // Wechsel nur für sich selbst.
        Assert.Throws<InvalidOperationException>(() => AdminLog.Append(before.Current, AdminAction.Rekey, "bert", annaMaterial.SigningPublicKey, "anna", anna));
        log.Add(AdminLog.Append(before.Current, AdminAction.Rekey, "anna", annaMaterial.SigningPublicKey, "anna", anna));
        var after = AdminLog.Verify(log, before.Head)!;
        Assert.NotNull(after);
        Assert.True(after.Current.PostQuantum);
        Assert.False(after.Current.AllHybrid);
        Assert.Equal(annaMaterial.SigningPublicKey, after.Current.KeyOf("anna"));
        // Alte klassische Bestätigungen gelten gegen den neuen Schlüssel nicht mehr (müssen neu unterschrieben werden).
        Assert.False(UserKeyProof.Check(after.Current, "anna", proof, "carol", carol.PublicKey));
        Assert.True(UserKeyProof.Check(before.Current, "anna", proof, "carol", carol.PublicKey));

        // Jetzt unterschreibt anna hybrid; ein zweiter Wechsel (auch zurück auf klassisch) ist nicht möglich.
        log.Add(AdminLog.Append(after.Current, AdminAction.Remove, "bert", null, "anna", anna));
        var final = AdminLog.Verify(log, null)!;
        Assert.Equal(HybridSignature.HybridSignatureSize, log[^1].Signature.Length);
        Assert.Throws<InvalidOperationException>(() => AdminLog.Append(final.Current, AdminAction.Rekey, "anna", annaMaterial.SigningPublicKey, "anna", anna));

        // Nach dem Umstieg nimmt das Log keine klassischen Schlüssel mehr auf.
        var ex = Assert.Throws<InvalidOperationException>(() => AdminLog.Append(final.Current, AdminAction.Add, "bert", bert0.SigningPublicKey, "anna", anna));
        Assert.Contains("quantensicher", ex.Message);
        AdminLog.Append(final.Current, AdminAction.Add, "bert", TeamCrypto.UpgradeKeys(bertLegacy, Pw).SigningPublicKey, "anna", anna);
    }

    [Fact]
    public void Manipulierter_Rekey_Eintrag_faellt_auf()
    {
        var annaLegacy = LegacyUser();
        using var anna0 = TeamCrypto.Unlock(annaLegacy, Pw);
        var log = new List<AdminLogEntry> { AdminLog.CreateFirst("anna", anna0) };
        var annaMaterial = TeamCrypto.UpgradeKeys(annaLegacy, Pw);
        using var anna = TeamCrypto.Unlock(annaMaterial, Pw);
        var rekey = AdminLog.Append(AdminLog.Verify(log, null)!.Current, AdminAction.Rekey, "anna", annaMaterial.SigningPublicKey, "anna", anna);
        Assert.NotNull(AdminLog.Verify([.. log, rekey], null));

        // Anderer ML-DSA-Teil im Eintrag: Signatur passt nicht mehr.
        Assert.Null(AdminLog.Verify([.. log, rekey with { SigningKey = Flip(annaMaterial.SigningPublicKey!, 100) }], null));
        // Eintrag mit fremdem Ed25519-Teil (selbst signiert): verletzt die Regel.
        var eve = TeamCrypto.UpgradeKeys(LegacyUser(), Pw);
        Assert.Null(AdminLog.Verify([.. log, rekey with { SigningKey = eve.SigningPublicKey }], null));
    }

    [Fact]
    public void Kette_mit_PQ_Merkmal_kann_nicht_zurueckfallen()
    {
        using var anna = TeamCrypto.Unlock(NewUser(), Pw);
        var history = AdminLog.Verify([AdminLog.CreateFirst("anna", anna)], null)!;
        using var k1 = Vault.CreateTeam();
        using var k2 = Vault.CreateTeam();
        using var k3 = Vault.CreateTeam();
        var l1 = KeyChain.Create(1, k1, history.Current, "anna", anna);
        var l2 = KeyChain.Create(2, k2, history.Current, "anna", anna, KeyChain.PostQuantumRequired);
        var l3classic = KeyChain.Create(3, k3, history.Current, "anna", anna);
        var l3pq = KeyChain.Create(3, k3, history.Current, "anna", anna, KeyChain.PostQuantumRequired);
        Assert.True(l2.PostQuantum);
        Assert.False(l1.PostQuantum);

        var head1 = (1, KeyChain.Hash(l1));
        Assert.NotNull(KeyChain.Verify([l1, l2], history, head1, 1, 2, k2));
        Assert.NotNull(KeyChain.Verify([l1, l2, l3pq], history, head1, 1, 3, k3));
        Assert.Null(KeyChain.Verify([l1, l2, l3classic], history, head1, 1, 3, k3));            // Merkmal fällt weg
        Assert.Null(KeyChain.Verify([l1, l2, l3classic], history, (2, KeyChain.Hash(l2)), 1, 3, k3));
        Assert.Null(KeyChain.Verify([l1, l2 with { Flags = 0 }], history, head1, 1, 2, k2));     // Merkmal abgestreift
        Assert.Null(KeyChain.Verify([l1, l3pq with { Generation = 2, Commitment = l2.Commitment }], history, head1, 1, 2, k2));
        Assert.NotEqual(KeyChain.Hash(l2), KeyChain.Hash(l2 with { Flags = 0 }));
    }
}
