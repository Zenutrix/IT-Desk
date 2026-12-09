using System.Security.Cryptography;
using System.Text;

namespace ITDesk.Crypto;

/// <summary>
/// Kurzer, vorlesbarer Fingerabdruck eines Signaturschlüssels (z. B. <c>7K3M-QX2D-9PRT-4HWA</c>). Beim Befördern zum
/// Administrator nennt der Benutzer seinen Fingerabdruck, und der befördernde Administrator vergleicht ihn: So fällt auf,
/// wenn der Datenbankbetreiber einen anderen Schlüssel in die Zeile geschrieben hat.
/// </summary>
public static class SigningFingerprint
{
    // Crockford-Base32: ohne I, L, O, U (Verwechslungsgefahr beim Vorlesen).
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private static readonly byte[] Context = "itdesk-fingerprint:v1"u8.ToArray();

    /// <summary>80 Bit aus SHA-256 über den Schlüssel, als 4 Gruppen à 4 Zeichen.</summary>
    public static string Of(ReadOnlySpan<byte> signingPublicKey)
    {
        var hash = SHA256.HashData([.. Context, .. signingPublicKey]);
        var sb = new StringBuilder(19);
        var buffer = 0;
        var bits = 0;
        var count = 0;
        foreach (var b in hash.AsSpan(0, 10))
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                if (count > 0 && count % 4 == 0) sb.Append('-');
                sb.Append(Alphabet[(buffer >> bits) & 31]);
                count++;
            }
        }
        return sb.ToString();
    }

    /// <summary>Passt die Eingabe zum Schlüssel? Groß-/Kleinschreibung, Leerzeichen und Bindestriche zählen nicht; O = 0, I/L = 1.</summary>
    public static bool Matches(string? input, ReadOnlySpan<byte> signingPublicKey)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;
        var normalized = Normalize(input);
        var expected = Of(signingPublicKey).Replace("-", "", StringComparison.Ordinal);
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(normalized), Encoding.ASCII.GetBytes(expected));
    }

    private static string Normalize(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var c in input.ToUpperInvariant())
        {
            switch (c)
            {
                case ' ' or '-' or '\t': continue;
                case 'O': sb.Append('0'); break;
                case 'I' or 'L': sb.Append('1'); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
}
