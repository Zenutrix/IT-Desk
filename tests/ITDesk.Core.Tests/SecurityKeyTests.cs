using System.Security.Cryptography;

namespace ITDesk.Core.Tests;

/// <summary>
/// FIDO2-Sicherheitsschlüssel (z. B. YubiKey) als zweiter Faktor: Registrierungsdaten lesen und Anmeldungen prüfen.
/// Die Testdaten erzeugt ein Software-Schlüssel im selben Format wie ein echter Authenticator.
/// </summary>
public class SecurityKeyTests
{
    private sealed class FakeAuthenticator
    {
        public readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public readonly byte[] CredentialId = RandomNumberGenerator.GetBytes(48);
        public uint Counter;
        public string RpId = SecurityKeys.RpId;

        public byte[] RegistrationData()
        {
            var p = Key.ExportParameters(false);
            // COSE-Schlüssel (CBOR-Map): kty=2 (EC2), alg=-7 (ES256), crv=1 (P-256), x, y
            var cose = new List<byte> { 0xA5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01, 0x21, 0x58, 0x20 };
            cose.AddRange(p.Q.X!);
            cose.AddRange([0x22, 0x58, 0x20]);
            cose.AddRange(p.Q.Y!);
            var data = new List<byte>(AuthHeader(0x41)); // UP + AT
            data.AddRange(new byte[16]); // AAGUID
            data.Add((byte)(CredentialId.Length >> 8));
            data.Add((byte)CredentialId.Length);
            data.AddRange(CredentialId);
            data.AddRange(cose);
            return [.. data];
        }

        public (byte[] AuthData, byte[] Signature) Sign(byte[] clientDataJson, byte flags = 0x01)
        {
            Counter++;
            var auth = AuthHeader(flags);
            var signed = auth.Concat(SHA256.HashData(clientDataJson)).ToArray();
            return (auth, Key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        }

        private byte[] AuthHeader(byte flags)
        {
            var h = new List<byte>(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(RpId))) { flags };
            h.AddRange([(byte)(Counter >> 24), (byte)(Counter >> 16), (byte)(Counter >> 8), (byte)Counter]);
            return [.. h];
        }
    }

    [Fact]
    public void Registration_reads_credential_and_public_key()
    {
        var a = new FakeAuthenticator();
        var key = SecurityKeys.ParseRegistration(a.RegistrationData(), a.CredentialId, "YubiKey 5C");
        Assert.Equal(Convert.ToBase64String(a.CredentialId), key.CredentialId);
        Assert.Equal("YubiKey 5C", key.Name);
        Assert.NotEmpty(key.PublicKey);
    }

    [Fact]
    public void Registration_for_other_rp_is_rejected()
    {
        var a = new FakeAuthenticator { RpId = "evil.example" };
        Assert.Throws<SecurityKeyException>(() => SecurityKeys.ParseRegistration(a.RegistrationData(), a.CredentialId, "x"));
    }

    [Fact]
    public void Registration_with_mismatching_credential_id_is_rejected()
    {
        var a = new FakeAuthenticator();
        Assert.Throws<SecurityKeyException>(() => SecurityKeys.ParseRegistration(a.RegistrationData(), RandomNumberGenerator.GetBytes(48), "x"));
    }

    [Fact]
    public void Valid_assertion_unlocks_and_raises_counter()
    {
        var a = new FakeAuthenticator();
        var config = new TwoFactorConfig();
        config.SecurityKeys.Add(SecurityKeys.ParseRegistration(a.RegistrationData(), a.CredentialId, "k"));
        var challenge = SecurityKeys.NewChallenge();
        var client = SecurityKeys.ClientData(challenge);
        var (auth, sig) = a.Sign(client);
        Assert.True(SecurityKeys.Accept(config, a.CredentialId, auth, client, sig));
        Assert.Equal(a.Counter, config.SecurityKeys[0].SignCount);
    }

    [Fact]
    public void Wrong_signature_or_unknown_key_is_rejected()
    {
        var a = new FakeAuthenticator();
        var other = new FakeAuthenticator();
        var config = new TwoFactorConfig();
        config.SecurityKeys.Add(SecurityKeys.ParseRegistration(a.RegistrationData(), a.CredentialId, "k"));
        var client = SecurityKeys.ClientData(SecurityKeys.NewChallenge());

        var (auth, sig) = other.Sign(client);
        Assert.False(SecurityKeys.Accept(config, a.CredentialId, auth, client, sig));   // fremder Schlüssel, bekannte ID
        Assert.False(SecurityKeys.Accept(config, other.CredentialId, auth, client, sig)); // unbekannte ID

        var (auth2, sig2) = a.Sign(client);
        var tampered = SecurityKeys.ClientData(SecurityKeys.NewChallenge());
        Assert.False(SecurityKeys.Accept(config, a.CredentialId, auth2, tampered, sig2)); // andere Challenge
    }

    [Fact]
    public void Assertion_without_user_presence_is_rejected()
    {
        var a = new FakeAuthenticator();
        var config = new TwoFactorConfig();
        config.SecurityKeys.Add(SecurityKeys.ParseRegistration(a.RegistrationData(), a.CredentialId, "k"));
        var client = SecurityKeys.ClientData(SecurityKeys.NewChallenge());
        var (auth, sig) = a.Sign(client, flags: 0x00);
        Assert.False(SecurityKeys.Accept(config, a.CredentialId, auth, client, sig));
    }

    [Fact]
    public void Replayed_counter_is_rejected()
    {
        var a = new FakeAuthenticator();
        var config = new TwoFactorConfig();
        config.SecurityKeys.Add(SecurityKeys.ParseRegistration(a.RegistrationData(), a.CredentialId, "k"));
        var client = SecurityKeys.ClientData(SecurityKeys.NewChallenge());
        var (auth, sig) = a.Sign(client);
        Assert.True(SecurityKeys.Accept(config, a.CredentialId, auth, client, sig));
        // Geklonter Schlüssel bzw. wiederholte Antwort: Zähler steigt nicht
        Assert.False(SecurityKeys.Accept(config, a.CredentialId, auth, client, sig));
    }

    [Fact]
    public void Counter_zero_keys_are_accepted_repeatedly()
    {
        // Manche Schlüssel (und Windows Hello) führen keinen Zähler: immer 0.
        var a = new FakeAuthenticator();
        var config = new TwoFactorConfig();
        config.SecurityKeys.Add(SecurityKeys.ParseRegistration(a.RegistrationData(), a.CredentialId, "k"));
        for (var i = 0; i < 2; i++)
        {
            a.Counter = uint.MaxValue; // Sign erhöht auf 0
            var client = SecurityKeys.ClientData(SecurityKeys.NewChallenge());
            var (auth, sig) = a.Sign(client);
            Assert.True(SecurityKeys.Accept(config, a.CredentialId, auth, client, sig));
        }
    }

    [Fact]
    public void Client_data_carries_type_and_challenge()
    {
        var challenge = new byte[] { 1, 2, 3, 250 };
        var json = System.Text.Encoding.UTF8.GetString(SecurityKeys.ClientData(challenge));
        Assert.Contains("\"type\":\"webauthn.get\"", json);
        Assert.Contains("\"challenge\":\"AQID-g\"", json);
        Assert.Contains("webauthn.create", System.Text.Encoding.UTF8.GetString(SecurityKeys.ClientData(challenge, create: true)));
    }
}
