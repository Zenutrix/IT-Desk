using System.Security.Cryptography;
using System.Text;

namespace ITDesk.Core;

/// <summary>Einstellungen der Zwei-Faktor-Sperre beim Programmstart (nur lokal, geschützt gespeichert).</summary>
public sealed class TwoFactorConfig
{
    /// <summary>TOTP-Geheimnis (Base32).</summary>
    public string Secret { get; set; } = "";

    /// <summary>SHA-256 der noch nicht benutzten Wiederherstellungscodes (Hex).</summary>
    public List<string> RecoveryHashes { get; set; } = [];

    /// <summary>Zufallswert, an den gemerkte Passwörter zusätzlich gebunden werden.</summary>
    public string CredentialKey { get; set; } = "";

    /// <summary>Zeitschritt des zuletzt akzeptierten Codes – derselbe Code gilt nur einmal.</summary>
    public long LastStep { get; set; }

    /// <summary>Zusätzlich registrierte Sicherheitsschlüssel (YubiKey, Windows Hello). Code und Wiederherstellung gelten weiter.</summary>
    public List<SecurityKeyInfo> SecurityKeys { get; set; } = [];
}

public enum TwoFactorOutcome { Ok, OkRecovery, Wrong, Reused }

/// <summary>
/// Zwei-Faktor-Sperre beim Öffnen von IT-Desk: Code aus einer Authenticator-App (TOTP, 30 s, 6 Ziffern) oder ein
/// einmal verwendbarer Wiederherstellungscode.
/// </summary>
public static class TwoFactorLock
{
    public const int RecoveryCount = 10;
    public const string Issuer = "IT-Desk";

    // Ohne leicht verwechselbare Zeichen (0/O, 1/I/L).
    private const string RecoveryAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    /// <summary>Neue Einstellungen samt Wiederherstellungscodes (nur jetzt im Klartext sichtbar).</summary>
    public static (TwoFactorConfig Config, IReadOnlyList<string> RecoveryCodes) Create()
    {
        var codes = new List<string>(RecoveryCount);
        for (var i = 0; i < RecoveryCount; i++) codes.Add(NewRecoveryCode());
        var config = new TwoFactorConfig
        {
            Secret = Totp.Base32Encode(RandomNumberGenerator.GetBytes(20)),
            RecoveryHashes = [.. codes.Select(HashRecovery)],
            CredentialKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        };
        return (config, codes);
    }

    /// <summary>Schlüssel zum Abtippen in die App, in Vierergruppen.</summary>
    public static string SetupKey(TwoFactorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return string.Join(' ', config.Secret.Chunk(4).Select(c => new string(c)));
    }

    /// <summary>otpauth-Adresse (z. B. für einen QR-Code oder Passwort-Manager).</summary>
    public static string SetupUri(TwoFactorConfig config, string account)
    {
        ArgumentNullException.ThrowIfNull(config);
        var label = Uri.EscapeDataString($"{Issuer}:{account}");
        return $"otpauth://totp/{label}?secret={config.Secret}&issuer={Uri.EscapeDataString(Issuer)}";
    }

    /// <summary>
    /// Prüft einen Code (±30 s Toleranz) oder Wiederherstellungscode. Bei Erfolg wird <paramref name="config"/> angepasst
    /// (letzter Zeitschritt bzw. verbrauchter Wiederherstellungscode) und muss gespeichert werden.
    /// </summary>
    public static TwoFactorOutcome Check(TwoFactorConfig config, string? input, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(config);
        var text = new string((input ?? "").Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant();
        if (text.Length == 6 && text.All(char.IsAsciiDigit))
        {
            if (Totp.TryParse(config.Secret, out _) is not { } totp) return TwoFactorOutcome.Wrong;
            var current = now.ToUnixTimeSeconds() / totp.Period;
            for (var step = current - 1; step <= current + 1; step++)
            {
                var expected = Encoding.ASCII.GetBytes(totp.Compute(DateTimeOffset.FromUnixTimeSeconds(step * totp.Period)));
                if (!CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(text))) continue;
                if (step <= config.LastStep) return TwoFactorOutcome.Reused;
                config.LastStep = step;
                return TwoFactorOutcome.Ok;
            }
            return TwoFactorOutcome.Wrong;
        }
        if (text.Length == 8)
        {
            var hash = HashRecovery(text);
            var index = config.RecoveryHashes.FindIndex(h => string.Equals(h, hash, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return TwoFactorOutcome.Wrong;
            config.RecoveryHashes.RemoveAt(index);
            return TwoFactorOutcome.OkRecovery;
        }
        return TwoFactorOutcome.Wrong;
    }

    private static string NewRecoveryCode()
    {
        Span<char> c = stackalloc char[8];
        for (var i = 0; i < c.Length; i++) c[i] = RecoveryAlphabet[RandomNumberGenerator.GetInt32(RecoveryAlphabet.Length)];
        return $"{c[..4]}-{c[4..]}";
    }

    private static string HashRecovery(string code)
    {
        var normalized = code.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(normalized)));
    }
}
