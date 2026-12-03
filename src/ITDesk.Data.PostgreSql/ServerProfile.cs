using System.Text.RegularExpressions;
using Npgsql;

namespace ITDesk.Data.PostgreSql;

/// <summary>Transportverschlüsselung zur Datenbank.</summary>
public enum TlsMode
{
    /// <summary>Verschlüsselt, Zertifikat und Hostname werden geprüft (empfohlen).</summary>
    VerifyFull,
    /// <summary>Verschlüsselt, Zertifikat wird nicht geprüft (z. B. selbstsigniert im internen Netz).</summary>
    Require,
    /// <summary>Unverschlüsselt – nur für lokale Tests. Inhalte bleiben trotzdem Ende-zu-Ende-verschlüsselt.</summary>
    Disable,
}

/// <summary>Verbindungsziel einer Server-Datenquelle (ohne Passwort). Wird als <c>postgresql://…</c>-Adresse gespeichert.</summary>
public sealed partial record ServerProfile(string Host, int Port, string Database, string Username, TlsMode Tls)
{
    public const string Scheme = "postgresql://";
    public const int DefaultPort = 5432;

    public static bool IsServerLocation(string? location) =>
        location is not null && location.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase);

    /// <summary>Adresse für „Zuletzt verwendet“ und die Standard-Datenquelle, z. B. <c>postgresql://anna@db01:5432/itdesk?tls=verify-full</c>.</summary>
    public string ToLocation() =>
        $"{Scheme}{Uri.EscapeDataString(Username)}@{(Host.Contains(':') ? $"[{Host}]" : Host)}:{Port}/{Uri.EscapeDataString(Database)}?tls={TlsText(Tls)}";

    public static bool TryParse(string? location, out ServerProfile profile)
    {
        profile = null!;
        if (!IsServerLocation(location) || !Uri.TryCreate(location, UriKind.Absolute, out var uri)) return false;
        var user = Uri.UnescapeDataString(uri.UserInfo);
        var db = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/'));
        var tls = TlsMode.VerifyFull;
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            if (part.StartsWith("tls=", StringComparison.OrdinalIgnoreCase)) tls = ParseTls(part[4..]);
        if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(db) || string.IsNullOrEmpty(uri.Host)) return false;
        profile = new ServerProfile(uri.Host.Trim('[', ']'), uri.IsDefaultPort || uri.Port <= 0 ? DefaultPort : uri.Port, db, user, tls);
        return true;
    }

    public string DisplayName => $"{Database} auf {Host}";

    public ServerProfile WithUser(string username) => this with { Username = username };

    private static string TlsText(TlsMode t) => t switch { TlsMode.Require => "require", TlsMode.Disable => "disable", _ => "verify-full" };
    private static TlsMode ParseTls(string s) => s.ToLowerInvariant() switch { "require" => TlsMode.Require, "disable" => TlsMode.Disable, _ => TlsMode.VerifyFull };

    /// <summary>Verbindungszeichenfolge; der Client meldet dabei seinen Schema-Stand (für die serverseitige Versionssperre).</summary>
    internal string ConnectionString(string password, string applicationName, int clientSchema) => new NpgsqlConnectionStringBuilder
    {
        Host = Host,
        Port = Port,
        Database = Database,
        Username = Username,
        Password = password,
        SslMode = Tls switch { TlsMode.Require => SslMode.Require, TlsMode.Disable => SslMode.Disable, _ => SslMode.VerifyFull },
        ApplicationName = applicationName,
        Options = $"-c itdesk.client_schema={clientSchema}",
        Timeout = 10,
        CommandTimeout = 60,
        KeepAlive = 30,
        MaxPoolSize = 10,
        // Bei TLS bindet SCRAM die Anmeldung zusätzlich an den verschlüsselten Kanal.
        ChannelBinding = ChannelBinding.Prefer,
    }.ConnectionString;

    /// <summary>Verbindungspool für dieses Ziel (schlanker Treiber für Native AOT).</summary>
    internal NpgsqlDataSource CreateDataSource(string password, string applicationName, int clientSchema = PgSchema.ClientSchema)
    {
        var builder = new NpgsqlSlimDataSourceBuilder(ConnectionString(password, applicationName, clientSchema));
        builder.EnableTransportSecurity();
        return builder.Build();
    }

    /// <summary>Zulässige Logins: Kleinbuchstaben, Ziffern, Punkt, Bindestrich, Unterstrich; beginnt mit Buchstabe.</summary>
    public static bool IsValidLogin(string? login) => login is not null && LoginRegex().IsMatch(login);

    [GeneratedRegex("^[a-z][a-z0-9._-]{1,62}$")]
    private static partial Regex LoginRegex();
}
