using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ITDesk.Core;

/// <summary>
/// Zeitbasierte Einmalcodes (TOTP, RFC 6238) – wie Google/Microsoft Authenticator.
/// Eingabe als otpauth-URI („otpauth://totp/…?secret=…“, z. B. aus einem QR-Code) oder als Base32-Geheimnis.
/// </summary>
public sealed class Totp
{
    private Totp(byte[] secret, string algorithm, int digits, int period, string? issuer, string? account)
    {
        Secret = secret;
        Algorithm = algorithm;
        Digits = digits;
        Period = period;
        Issuer = issuer;
        Account = account;
    }

    public byte[] Secret { get; }
    /// <summary>SHA1 (Standard), SHA256 oder SHA512.</summary>
    public string Algorithm { get; }
    public int Digits { get; }
    public int Period { get; }
    public string? Issuer { get; }
    public string? Account { get; }

    /// <summary>Liest eine otpauth-URI oder ein Base32-Geheimnis; null, wenn ungültig.</summary>
    public static Totp? TryParse(string? input, out string? error)
    {
        error = null;
        var text = input?.Trim() ?? "";
        if (text.Length == 0) { error = "Kein Geheimnis angegeben."; return null; }

        if (!text.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
        {
            var raw = Base32Decode(text);
            if (raw is null || raw.Length < 10) { error = "Das Geheimnis ist kein gültiger Base32-Text (mindestens 16 Zeichen A–Z, 2–7)."; return null; }
            return new Totp(raw, "SHA1", 6, 30, null, null);
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !uri.Host.Equals("totp", StringComparison.OrdinalIgnoreCase))
        {
            error = uri?.Host.Equals("hotp", StringComparison.OrdinalIgnoreCase) == true
                ? "Zählerbasierte Codes (HOTP) werden nicht unterstützt – nur zeitbasierte (TOTP)."
                : "Ungültige otpauth-Adresse.";
            return null;
        }

        var query = ParseQuery(uri.Query);
        var secret = query.TryGetValue("secret", out var s) ? Base32Decode(s) : null;
        if (secret is null || secret.Length < 10) { error = "Die otpauth-Adresse enthält kein gültiges Geheimnis."; return null; }

        var algorithm = (query.GetValueOrDefault("algorithm") ?? "SHA1").ToUpperInvariant();
        if (algorithm is not ("SHA1" or "SHA256" or "SHA512")) { error = $"Algorithmus {algorithm} wird nicht unterstützt."; return null; }

        var digits = int.TryParse(query.GetValueOrDefault("digits"), NumberStyles.None, CultureInfo.InvariantCulture, out var d) ? d : 6;
        var period = int.TryParse(query.GetValueOrDefault("period"), NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : 30;
        if (digits is < 6 or > 8) { error = "Nur 6 bis 8 Stellen werden unterstützt."; return null; }
        if (period is < 10 or > 300) { error = "Ungültiges Zeitintervall."; return null; }

        var label = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        string? issuer = query.GetValueOrDefault("issuer"), account = label;
        var colon = label.IndexOf(':');
        if (colon >= 0)
        {
            issuer ??= label[..colon].Trim();
            account = label[(colon + 1)..].Trim();
        }
        return new Totp(secret, algorithm, digits, period, NullIfEmpty(issuer), NullIfEmpty(account));
    }

    /// <summary>Normalisierte otpauth-URI zum Speichern.</summary>
    public string ToUri()
    {
        var label = Uri.EscapeDataString(Issuer is null ? Account ?? "IT-Desk" : $"{Issuer}:{Account}");
        var sb = new StringBuilder($"otpauth://totp/{label}?secret={Base32Encode(Secret)}");
        if (Issuer is not null) sb.Append("&issuer=").Append(Uri.EscapeDataString(Issuer));
        if (Algorithm != "SHA1") sb.Append("&algorithm=").Append(Algorithm);
        if (Digits != 6) sb.Append("&digits=").Append(Digits.ToString(CultureInfo.InvariantCulture));
        if (Period != 30) sb.Append("&period=").Append(Period.ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    public string Compute(DateTimeOffset time)
    {
        var counter = time.ToUnixTimeSeconds() / Period;
        Span<byte> msg = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(msg, counter);
        var hash = Algorithm switch
        {
            "SHA256" => HMACSHA256.HashData(Secret, msg),
            "SHA512" => HMACSHA512.HashData(Secret, msg),
            _ => HMACSHA1.HashData(Secret, msg),
        };
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        var code = binary % (int)Math.Pow(10, Digits);
        return code.ToString(CultureInfo.InvariantCulture).PadLeft(Digits, '0');
    }

    public int SecondsRemaining(DateTimeOffset time) => Period - (int)(time.ToUnixTimeSeconds() % Period);

    /// <summary>Fragt der Server nach einem Einmalcode? (keyboard-interactive-Prompt)</summary>
    public static bool LooksLikeOtpPrompt(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        var p = prompt.ToLowerInvariant();
        if (p.Contains("password") || p.Contains("passwort") || p.Contains("kennwort")) return p.Contains("one-time") || p.Contains("otp");
        return p.Contains("verification code") || p.Contains("verification") || p.Contains("otp") || p.Contains("one-time")
            || p.Contains("token") || p.Contains("2fa") || p.Contains("authenticator") || p.Contains("einmal") || p.Contains("bestätigungscode")
            || p.Contains("code");
    }

    // ---- Base32 (RFC 4648) ----

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static byte[]? Base32Decode(string text)
    {
        var clean = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is ' ' or '-' or '=') continue;
            var u = char.ToUpperInvariant(c);
            if (Alphabet.IndexOf(u) < 0) return null;
            clean.Append(u);
        }
        if (clean.Length == 0) return null;

        var bytes = new List<byte>(clean.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var c in clean.ToString())
        {
            buffer = (buffer << 5) | Alphabet.IndexOf(c);
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(buffer >> bits));
                buffer &= (1 << bits) - 1;
            }
        }
        return [.. bytes];
    }

    public static string Base32Encode(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                sb.Append(Alphabet[(buffer >> bits) & 31]);
            }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            result[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
        }
        return result;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
