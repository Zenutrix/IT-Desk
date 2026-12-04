using System.Net.Sockets;
using System.Security.Authentication;
using ITDesk.Core;
using ITDesk.Data.Server;
using Npgsql;

namespace ITDesk.Data.PostgreSql;

/// <summary>Übersetzt Treiber- und Serverfehler in verständliche Meldungen.</summary>
internal static class PgErrors
{
    public static bool IsConnectionProblem(Exception ex) => ex switch
    {
        PostgresException pe => pe.SqlState is "57P01" or "57P02" or "57P03" or "53300" or "08006" or "08001" or "08004",
        NpgsqlException ne => ne.IsTransient || ne.InnerException is SocketException or TimeoutException or IOException,
        SocketException or TimeoutException => true,
        _ => false,
    };

    internal const string AclDenied = "Der Server hat die Änderung abgelehnt: Für diesen Ordner (oder einen Unterordner darin) fehlen dir die Rechte (Ordnerberechtigungen).";

    public static Exception Translate(Exception ex, ServerProfile profile)
    {
        if (ex is DataSourceException or WrongPasswordException or ConflictException or OperationCanceledException or ArgumentException)
            return ex;
        var target = $"{profile.Host}:{profile.Port}";
        switch (ex)
        {
            case PostgresException pe:
                return pe.SqlState switch
                {
                    "28P01" => new WrongPasswordException("Benutzername oder Passwort ist falsch."),
                    "28000" => new DataSourceException($"Der Server lässt diese Anmeldung nicht zu (pg_hba.conf, siehe docs/SERVER-SETUP.md): {pe.MessageText}", ex),
                    "3D000" => new ServerNotSetUpException($"Die Datenbank „{profile.Database}“ existiert auf {target} nicht."),
                    "42501" => new DataSourceException(pe.MessageText.StartsWith("permission denied", StringComparison.OrdinalIgnoreCase)
                        ? "Dafür fehlen die Rechte (Rolle „Nur lesen“ oder kein Administrator)."
                        : pe.MessageText.Contains("row-level security", StringComparison.OrdinalIgnoreCase)
                            ? AclDenied
                            : pe.MessageText, ex),
                    "22023" or "42710" or "P0001" => new DataSourceException(pe.MessageText, ex),
                    "23505" when pe.TableName == "users" => new DataSourceException("Diesen Benutzer gibt es bereits.", ex),
                    "23505" => new ConflictException("Der Datensatz wurde gleichzeitig von jemand anderem angelegt. Die Ansicht wird neu geladen."),
                    "53300" => new DataSourceException("Der Server hat keine freien Verbindungen mehr (max_connections).", ex),
                    "57P03" => new DataSourceException("Der Datenbankserver startet gerade. Bitte gleich noch einmal versuchen.", ex),
                    _ => new DataSourceException($"Datenbankfehler: {pe.MessageText} ({pe.SqlState})", ex),
                };
            case NpgsqlException ne when ne.InnerException is AuthenticationException:
                return new DataSourceException(profile.Tls == TlsMode.VerifyFull
                    ? $"Die verschlüsselte Verbindung zu {target} ist fehlgeschlagen: Das Server-Zertifikat ist nicht vertrauenswürdig oder passt nicht zum Namen. Zertifikat installieren oder Verbindung „Verschlüsselt, Zertifikat nicht prüfen“ wählen."
                    : $"Die verschlüsselte Verbindung zu {target} ist fehlgeschlagen: {ne.InnerException.Message}", ex);
            case NpgsqlException ne when ne.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase) || ne.Message.Contains("TLS", StringComparison.OrdinalIgnoreCase):
                return new DataSourceException(profile.Host is "localhost" or "127.0.0.1" or "::1"
                    ? $"Der Server {target} unterstützt keine verschlüsselte Verbindung (TLS). Für einen lokalen Testserver (z. B. Docker) unter „Verbindung“ „Unverschlüsselt“ wählen."
                    : $"Der Server {target} unterstützt keine verschlüsselte Verbindung (TLS). TLS auf dem Server einschalten (docs/SERVER-SETUP.md, Abschnitt 4) oder – nur für Tests – „Unverschlüsselt“ wählen.", ex);
            case NpgsqlException or SocketException or TimeoutException when IsConnectionProblem(ex):
                return new DataSourceException($"Der Datenbankserver {target} ist nicht erreichbar.", ex);
            case NpgsqlException ne:
                return new DataSourceException($"Datenbankfehler: {ne.Message}", ex);
            default:
                return ex;
        }
    }
}
