using System.Security.Cryptography;
using System.Text;

namespace ITDesk.Data.PostgreSql;

/// <summary>
/// Erzeugt PostgreSQL-Passwort-Hashes (SCRAM-SHA-256) auf dem Client. So wird bei CREATE/ALTER ROLE nie das
/// Klartext-Passwort an den Server geschickt (und landet nicht in Server-Logs oder pg_stat_statements).
/// </summary>
public static class Scram
{
    public const int Iterations = 4096;

    public static string CreateVerifier(string password, byte[]? salt = null, int iterations = Iterations)
    {
        salt ??= RandomNumberGenerator.GetBytes(16);
        var pw = Encoding.UTF8.GetBytes(password);
        var salted = Rfc2898DeriveBytes.Pbkdf2(pw, salt, iterations, HashAlgorithmName.SHA256, 32);
        try
        {
            var clientKey = HMACSHA256.HashData(salted, "Client Key"u8);
            var storedKey = SHA256.HashData(clientKey);
            var serverKey = HMACSHA256.HashData(salted, "Server Key"u8);
            return $"SCRAM-SHA-256${iterations}:{Convert.ToBase64String(salt)}${Convert.ToBase64String(storedKey)}:{Convert.ToBase64String(serverKey)}";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pw);
            CryptographicOperations.ZeroMemory(salted);
        }
    }
}
