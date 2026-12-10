using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using NSec.Cryptography;

[assembly: InternalsVisibleTo("ITDesk.Core.Tests")]
[assembly: InternalsVisibleTo("ITDesk.Data.Server")]

namespace ITDesk.Crypto;

/// <summary>
/// Passwort für das Datenbank-Login eines Team-Benutzers.
/// <para>
/// Das eingegebene Passwort schützt den privaten Schlüssel (und damit den Team-Schlüssel). Der Datenbankserver darf es
/// deshalb nie sehen. Er bekommt nur einen Wert, der mit Argon2id daraus abgeleitet ist: Wer die Datenbank betreibt,
/// kommt vom Login-Passwort nur durch Raten mit vollen Argon2id-Kosten zurück zum eigentlichen Passwort. Das ist nicht
/// billiger als ein direkter Angriff auf den verpackten privaten Schlüssel.
/// </para>
/// <para>
/// Bewusst ohne Server- oder Datenbankbezug im Salt: Umbenennen, Wiederherstellen unter anderem Namen oder ein Proxy-Alias
/// würden sonst jedes Login ungültig machen und das ganze Team aussperren.
/// </para>
/// </summary>
public static class DbCredential
{
    // Alles hier gehört zum Format „Itd1-“: Jede Änderung (Präfix, Domäne, Kosten, Kodierung) ändert jedes Login-Passwort
    // und sperrt alle Konten aus. Der Known-Answer-Test in SecurityHardeningTests bemerkt das.
    // Stärkere Werte nur mit neuem Präfix (z. B. „Itd2-“) und eigener Umstellung.
    // Präfix mit Groß-, Kleinbuchstabe, Ziffer und Sonderzeichen, damit Kennwortrichtlinien (SQL Server) immer erfüllt sind.
    private const string Prefix = "Itd1-";
    private const string Domain = "itdesk-db-login:v1\0";
    private const int MemoryKiB = 64 * 1024; // nicht an Vault.DefaultMemoryKiB koppeln
    private const int Passes = 3;

    /// <summary>Leitet das Datenbank-Passwort für <paramref name="login"/> ab. Gleiche Eingaben ergeben immer denselben Wert.</summary>
    public static string Derive(string password, string login) => Derive(password, login, MemoryKiB, Passes);

    /// <summary>Nur für Tests: andere Kosten ergeben ein anderes, ungültiges Login.</summary>
    internal static string Derive(string password, string login, int memoryKiB, int passes)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentException.ThrowIfNullOrEmpty(login);
        // Salt je Login (Domänentrennung vom Salt des privaten Schlüssels, der zufällig ist und in der Datenbank liegt).
        var salt = SHA256.HashData(Encoding.UTF8.GetBytes(Domain + login))[..16];
        var kdf = PasswordBasedKeyDerivationAlgorithm.Argon2id(new Argon2Parameters
        {
            DegreeOfParallelism = 1,
            MemorySize = memoryKiB,
            NumberOfPasses = passes,
        });
        var bytes = kdf.DeriveBytes(password, salt, 32);
        try
        {
            return Prefix + Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
