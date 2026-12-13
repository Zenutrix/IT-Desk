using System.Text.RegularExpressions;

namespace ITDesk.Data.Server;

/// <summary>Art des Datenbankservers einer Team-Datenquelle.</summary>
public enum ServerKind
{
    PostgreSql,
    SqlServer,
}

/// <summary>Transportverschlüsselung zur Datenbank.</summary>
public enum TlsMode
{
    /// <summary>Verschlüsselt, Zertifikat und Hostname werden geprüft (empfohlen).</summary>
    VerifyFull,
    /// <summary>Verschlüsselt, Zertifikat wird nicht geprüft (z. B. selbstsigniert im internen Netz).</summary>
    Require,
    /// <summary>Unverschlüsselt – nur für lokale Tests. Inhalte bleiben trotzdem Ende-zu-Ende-verschlüsselt.</summary>
    Disable,
    /// <summary>
    /// Verschlüsselt, vertraut wird genau dem einmal bestätigten Zertifikat (Fingerabdruck, siehe <see cref="ServerCertificates"/>).
    /// Ohne Zertifizierungsstelle und ohne Zertifikat auf den Clients; Name oder IP-Adresse spielen keine Rolle.
    /// </summary>
    Pinned,
}

/// <summary>
/// Verbindungsziel einer Server-Datenquelle (ohne Passwort). Wird als Adresse gespeichert:
/// <c>postgresql://anna@db01:5432/itdesk?tls=verify-full</c> bzw. <c>sqlserver://anna@db01:1433/itdesk?tls=verify-full</c>.
/// </summary>
public sealed partial record ServerProfile(string Host, int Port, string Database, string Username, TlsMode Tls, ServerKind Kind = ServerKind.PostgreSql)
{
    public const string PgScheme = "postgresql://";
    public const string SqlScheme = "sqlserver://";

    public static int DefaultPortFor(ServerKind kind) => kind == ServerKind.SqlServer ? 1433 : 5432;

    public static string SchemeFor(ServerKind kind) => kind == ServerKind.SqlServer ? SqlScheme : PgScheme;

    /// <summary>Anzeigename des Produkts.</summary>
    public static string ProductName(ServerKind kind) => kind == ServerKind.SqlServer ? "SQL Server" : "PostgreSQL";

    public string Product => ProductName(Kind);

    public static bool IsServerLocation(string? location) =>
        location is not null && (location.StartsWith(PgScheme, StringComparison.OrdinalIgnoreCase)
                                 || location.StartsWith(SqlScheme, StringComparison.OrdinalIgnoreCase));

    public string ToLocation() =>
        $"{SchemeFor(Kind)}{Uri.EscapeDataString(Username)}@{(Host.Contains(':') ? $"[{Host}]" : Host)}:{Port}/{Uri.EscapeDataString(Database)}?tls={TlsText(Tls)}";

    public static bool TryParse(string? location, out ServerProfile profile)
    {
        profile = null!;
        if (!IsServerLocation(location) || !Uri.TryCreate(location, UriKind.Absolute, out var uri)) return false;
        var kind = location!.StartsWith(SqlScheme, StringComparison.OrdinalIgnoreCase) ? ServerKind.SqlServer : ServerKind.PostgreSql;
        var user = Uri.UnescapeDataString(uri.UserInfo);
        var db = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/'));
        var tls = TlsMode.VerifyFull;
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            if (part.StartsWith("tls=", StringComparison.OrdinalIgnoreCase)) tls = ParseTls(part[4..]);
        if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(db) || string.IsNullOrEmpty(uri.Host)) return false;
        profile = new ServerProfile(uri.Host.Trim('[', ']'), uri.IsDefaultPort || uri.Port <= 0 ? DefaultPortFor(kind) : uri.Port, db, user, tls, kind);
        return true;
    }

    public string DisplayName => $"{Database} auf {Host}";

    public ServerProfile WithUser(string username) => this with { Username = username };

    private static string TlsText(TlsMode t) => t switch
    {
        TlsMode.Require => "require", TlsMode.Disable => "disable", TlsMode.Pinned => "pinned", _ => "verify-full",
    };

    private static TlsMode ParseTls(string s) => s.ToLowerInvariant() switch
    {
        "require" => TlsMode.Require, "disable" => TlsMode.Disable, "pinned" => TlsMode.Pinned, _ => TlsMode.VerifyFull,
    };

    /// <summary>Zulässige Logins: Kleinbuchstaben, Ziffern, Punkt, Bindestrich, Unterstrich; beginnt mit Buchstabe.</summary>
    public static bool IsValidLogin(string? login) => login is not null && LoginRegex().IsMatch(login);

    [GeneratedRegex(@"\A[a-z][a-z0-9._-]{1,62}\z")] // \z: „$“ ließe einen abschließenden Zeilenumbruch zu
    private static partial Regex LoginRegex();
}
