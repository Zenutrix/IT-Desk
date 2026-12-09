using System.Text.RegularExpressions;
using ITDesk.Crypto;
using NSec.Cryptography;
using Xunit;

namespace ITDesk.Core.Tests;

/// <summary>Persönliche Signaturschlüssel, Fingerabdruck und Administrator-Log.</summary>
public class AdminSigningTests
{
    private const int Mem = 8 * 1024;

    internal static UserKeyMaterial NewUser(string password) =>
        TeamCrypto.AddSigningKey(TeamCrypto.CreateUserKeys(password, Mem, 1), password);

    internal static UserPrivateKey NewSigner(string password = "Test-Passwort-1") => TeamCrypto.Unlock(NewUser(password), password);

    // ───────────── Signaturschlüssel ─────────────

    [Fact]
    public void Signaturschluessel_ueberlebt_Passwortwechsel()
    {
        var material = NewUser("Anna-Passwort-1");
        Assert.NotNull(material.SigningPublicKey);
        var changed = TeamCrypto.ChangePassword(material, "Anna-Passwort-1", "Anna-Passwort-2");
        Assert.Equal(material.SigningPublicKey, changed.SigningPublicKey);

        using var key = TeamCrypto.Unlock(changed, "Anna-Passwort-2");
        Assert.Equal(material.SigningPublicKey, key.SigningPublicKey);
        var message = "Hallo"u8.ToArray();
        var signature = key.Sign(message);
        var pub = PublicKey.Import(SignatureAlgorithm.Ed25519, key.SigningPublicKey, KeyBlobFormat.RawPublicKey);
        Assert.True(SignatureAlgorithm.Ed25519.Verify(pub, message, signature));
    }

    [Fact]
    public void Ohne_Signaturschluessel_kann_nicht_signiert_werden()
    {
        var material = TeamCrypto.CreateUserKeys("Anna-Passwort-1", Mem, 1);
        using var key = TeamCrypto.Unlock(material, "Anna-Passwort-1");
        Assert.Null(key.SigningPublicKey);
        Assert.Throws<InvalidOperationException>(() => key.Sign("x"u8));
        // Passwortwechsel ohne Signaturschlüssel bleibt ohne.
        Assert.Null(TeamCrypto.ChangePassword(material, "Anna-Passwort-1", "Anna-Passwort-2").SigningPublicKey);
    }

    [Fact]
    public void AddSigningKey_mit_falschem_Passwort_oder_doppelt_wirft()
    {
        var material = TeamCrypto.CreateUserKeys("Anna-Passwort-1", Mem, 1);
        Assert.Throws<WrongPasswordException>(() => TeamCrypto.AddSigningKey(material, "falsch-falsch"));
        var with = TeamCrypto.AddSigningKey(material, "Anna-Passwort-1");
        Assert.Throws<InvalidOperationException>(() => TeamCrypto.AddSigningKey(with, "Anna-Passwort-1"));
    }

    [Fact]
    public void Fingerabdruck_Format_und_Vergleich()
    {
        using var a = NewSigner();
        using var b = NewSigner();
        var fp = SigningFingerprint.Of(a.SigningPublicKey!);
        Assert.Matches(new Regex("^[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}$"), fp);
        Assert.True(SigningFingerprint.Matches(fp, a.SigningPublicKey!));
        Assert.True(SigningFingerprint.Matches(" " + fp.Replace("-", "").ToLowerInvariant() + " ", a.SigningPublicKey!));
        Assert.True(SigningFingerprint.Matches(fp.Replace('0', 'O').Replace('1', 'I'), a.SigningPublicKey!));
        Assert.False(SigningFingerprint.Matches(fp, b.SigningPublicKey!));
        Assert.False(SigningFingerprint.Matches("", a.SigningPublicKey!));
    }

    [Fact]
    public void Unlock_lehnt_fremden_oeffentlichen_Schluessel_ab()
    {
        var anna = NewUser("Anna-Passwort-1");
        var eve = NewUser("Eve-Passwort-1");
        // Betreiber tauscht in Annas Zeile den öffentlichen Schlüssel aus.
        Assert.Throws<InvalidDataSourceException>(() => TeamCrypto.Unlock(new UserKeyMaterial
        {
            PublicKey = eve.PublicKey, WrappedPrivateKey = anna.WrappedPrivateKey, Salt = anna.Salt, MemoryKiB = anna.MemoryKiB, Passes = anna.Passes,
            SigningPublicKey = anna.SigningPublicKey, WrappedSigningKey = anna.WrappedSigningKey,
        }, "Anna-Passwort-1"));
        // Auch vor dem Schreiben eines neuen Signaturschlüssels und beim Passwortwechsel.
        var plain = TeamCrypto.CreateUserKeys("Anna-Passwort-1", Mem, 1);
        var swapped = new UserKeyMaterial
        {
            PublicKey = eve.PublicKey, WrappedPrivateKey = plain.WrappedPrivateKey, Salt = plain.Salt, MemoryKiB = plain.MemoryKiB, Passes = plain.Passes,
        };
        Assert.Throws<InvalidDataSourceException>(() => TeamCrypto.AddSigningKey(swapped, "Anna-Passwort-1"));
        Assert.Throws<InvalidDataSourceException>(() => TeamCrypto.ChangePassword(swapped, "Anna-Passwort-1", "Anna-Passwort-2"));
    }

    [Theory]
    [InlineData("bob\n")]
    [InlineData("Bob")]
    [InlineData("b")]
    public void Ungueltige_Logins_werden_abgelehnt(string login)
    {
        Assert.False(ITDesk.Data.Server.ServerProfile.IsValidLogin(login));
        Assert.True(ITDesk.Data.Server.ServerProfile.IsValidLogin("bob"));
    }

        // ───────────── Administrator-Log ─────────────

    /// <summary>anna (1) → fügt bert hinzu (2) → bert entfernt anna (3).</summary>
    private static (List<AdminLogEntry> Log, UserPrivateKey Anna, UserPrivateKey Bert) ThreeEntries()
    {
        var anna = NewSigner();
        var bert = NewSigner();
        var log = new List<AdminLogEntry> { AdminLog.CreateFirst("anna", anna) };
        log.Add(AdminLog.Append(AdminLog.Verify(log, null)!.Current, AdminAction.Add, "bert", bert.SigningPublicKey, "anna", anna));
        log.Add(AdminLog.Append(AdminLog.Verify(log, null)!.Current, AdminAction.Remove, "anna", null, "bert", bert));
        return (log, anna, bert);
    }

    [Fact]
    public void Log_waechst_nur_mit_Signatur_eines_Admins()
    {
        var (log, anna, bert) = ThreeEntries();
        using (anna)
        using (bert)
        {
            var history = AdminLog.Verify(log, null);
            Assert.NotNull(history);
            Assert.Equal(["bert"], history.Current.Logins);
            Assert.Equal(3, history.Current.Seq);
            Assert.True(history.At(2).IsAdmin("anna"));
            Assert.True(history.At(2).IsAdmin("BERT"));
            Assert.False(history.At(1).IsAdmin("bert"));
            Assert.Equal(bert.SigningPublicKey, history.Current.KeyOf("bert"));
            Assert.Throws<ArgumentOutOfRangeException>(() => history.At(4));

            // Gemerkter Stand passt.
            var head = history.Head;
            Assert.NotNull(AdminLog.Verify(log, head));
            Assert.NotNull(AdminLog.Verify(log, (2, history.At(2).Hash)));
        }
    }

    [Fact]
    public void Veraendertes_oder_gekuerztes_Log_faellt_auf()
    {
        var (log, anna, bert) = ThreeEntries();
        using (anna)
        using (bert)
        {
            var head = AdminLog.Verify(log, null)!.Head;

            var flipped = log[1] with { Signature = [.. log[1].Signature.Select((b, i) => i == 0 ? (byte)(b ^ 1) : b)] };
            Assert.Null(AdminLog.Verify([log[0], flipped, log[2]], null));
            Assert.Null(AdminLog.Verify([log[0], log[2]], null));                 // Lücke
            Assert.Null(AdminLog.Verify([log[0], log[2], log[1]], null));         // Reihenfolge
            Assert.Null(AdminLog.Verify([log[0], log[1]], head));                 // gekürzt unter gemerkten Stand
            Assert.Null(AdminLog.Verify(log, (3, new byte[32])));                 // gemerkter Hash weicht ab
            Assert.Null(AdminLog.Verify([], null));
            Assert.Null(AdminLog.Verify([log[0] with { Login = "eve" }], null));  // erster Eintrag umgeschrieben

            // Eintrag 2 durch einen anderen ersetzt (gleiche Nummer, anderer Inhalt) → Hash von 3 passt nicht mehr.
            using var eve = NewSigner();
            var replaced = AdminLog.Append(AdminLog.Verify([log[0]], null)!.Current, AdminAction.Add, "eve", eve.SigningPublicKey, "anna", anna);
            Assert.Null(AdminLog.Verify([log[0], replaced, log[2]], null));
        }
    }

    [Fact]
    public void Nicht_Admin_kann_nicht_anhaengen()
    {
        var (log, anna, bert) = ThreeEntries();
        using (anna)
        using (bert)
        {
            var current = AdminLog.Verify(log, null)!.Current;
            // anna ist entfernt, ihr Eintrag wäre ungültig.
            Assert.Throws<InvalidOperationException>(() => AdminLog.Append(current, AdminAction.Add, "carol", bert.SigningPublicKey, "anna", anna));
            // Name eines Admins, aber falscher Schlüssel.
            Assert.Throws<InvalidOperationException>(() => AdminLog.Append(current, AdminAction.Add, "carol", anna.SigningPublicKey, "bert", anna));

            // Handgebauter Eintrag von anna (mit Roster von vor ihrer Entfernung signiert) an Stelle 4 → Log ungültig.
            var stale = AdminLog.Verify(log, null)!;
            var forged = AdminLog.Append(stale.At(2), AdminAction.Add, "carol", anna.SigningPublicKey, "anna", anna);
            Assert.Null(AdminLog.Verify([.. log, forged with { Seq = 4 }], null));
        }
    }

    [Fact]
    public void Regeln_fuer_Hinzufuegen_und_Entfernen()
    {
        using var anna = NewSigner();
        using var bert = NewSigner();
        var log = new List<AdminLogEntry> { AdminLog.CreateFirst("anna", anna) };
        var current = AdminLog.Verify(log, null)!.Current;
        Assert.Throws<InvalidOperationException>(() => AdminLog.Append(current, AdminAction.Remove, "anna", null, "anna", anna));  // letzter
        Assert.Throws<InvalidOperationException>(() => AdminLog.Append(current, AdminAction.Add, "anna", bert.SigningPublicKey, "anna", anna)); // schon Admin
        Assert.Throws<InvalidOperationException>(() => AdminLog.Append(current, AdminAction.Add, "bert", null, "anna", anna));     // ohne Schlüssel
        Assert.Throws<InvalidOperationException>(() => AdminLog.Append(current, AdminAction.Remove, "bert", null, "anna", anna));  // kein Admin
    }
}
