using ITDesk.Core;
using ITDesk.Core.Updates;

namespace ITDesk.Data.Server;

/// <summary>Rolle eines Benutzers in einer Server-Datenquelle.</summary>
public enum ServerRole
{
    /// <summary>Nur lesen und verbinden.</summary>
    ReadOnly,
    /// <summary>Sitzungen, Ordner und Bibliothek bearbeiten.</summary>
    User,
    /// <summary>Zusätzlich Benutzer und Rechte verwalten.</summary>
    Admin,
}

public static class ServerRoles
{
    public static string ToDb(this ServerRole role) => role switch { ServerRole.Admin => "admin", ServerRole.User => "user", _ => "readonly" };
    public static ServerRole FromDb(string? s) => s switch { "admin" => ServerRole.Admin, "user" => ServerRole.User, _ => ServerRole.ReadOnly };
    public static string Display(this ServerRole role) => role switch { ServerRole.Admin => "Administrator", ServerRole.User => "Bearbeiten", _ => "Nur lesen" };
}

/// <summary>Benutzer einer Server-Datenquelle (Ansicht für die Benutzerverwaltung).</summary>
public sealed record ServerUser(string Login, string? DisplayName, ServerRole Role, bool MustChangePassword, DateTimeOffset CreatedAt, string CreatedBy);

/// <summary>Mitglied einer Ordnerberechtigung: darf den Ordner sehen und – mit <see cref="CanEdit"/> und passender Rolle – ändern.</summary>
public sealed record FolderAclMember(string Login, bool CanEdit);

/// <summary>
/// Eingeschränkter Ordner: Er und alles darunter ist nur für die <see cref="Members"/> sichtbar (Administratoren sehen immer alles).
/// Keine Mitglieder = nur Administratoren.
/// </summary>
public sealed record FolderAcl(Guid FolderId, IReadOnlyList<FolderAclMember> Members, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>Filter und Seite für das Änderungsprotokoll.</summary>
public sealed record AuditQuery(
    string? Login = null,
    IReadOnlyList<string>? Tables = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    string? Item = null,
    int Offset = 0,
    int Limit = 100);

/// <summary>Eine Zeile des Änderungsprotokolls (<c>itdesk.audit</c>).</summary>
public sealed record AuditRecord(long Id, DateTimeOffset At, string Login, string Table, string Item, string Operation, long? Version);

/// <summary>Eine Seite des Protokolls samt Gesamtzahl der Treffer.</summary>
public sealed record AuditPage(IReadOnlyList<AuditRecord> Records, long Total);

/// <summary>Zustand einer Datenbank aus Sicht der Einrichtung.</summary>
public enum ServerStatus
{
    /// <summary>Eingerichtet und mit diesem Programm nutzbar.</summary>
    Ready,
    /// <summary>Datenbank existiert, IT-Desk ist dort noch nicht eingerichtet.</summary>
    NotSetUp,
    /// <summary>Die Datenbank existiert noch nicht.</summary>
    DatabaseMissing,
    /// <summary>Eingerichtet, aber älterer Schema-Stand – Einrichtung erneut ausführen (Aktualisieren).</summary>
    NeedsUpgrade,
    /// <summary>Die Datenbank verlangt eine neuere IT-Desk-Version.</summary>
    ClientTooOld,
}

/// <summary>Ergebnis der Prüfung vor der Einrichtung.</summary>
public sealed record ServerProbe(ServerStatus Status, string ServerVersion, bool CanSetUp, bool IsSuperuser, string? Hint);

/// <summary>Server erreichbar, aber IT-Desk ist in dieser Datenbank (noch) nicht eingerichtet.</summary>
public sealed class ServerNotSetUpException(string message) : DataSourceException(message);

/// <summary>Einrichtung oder Aktualisierung des Schemas nicht möglich.</summary>
public sealed class DataSourceSetupException(string message) : DataSourceException(message);

/// <summary>Der Zugang des Benutzers zu dieser Datenquelle wurde entfernt (lokaler Cache wird gelöscht).</summary>
public sealed class AccessRevokedException() : DataSourceException("Dein Zugang zu dieser Datenquelle wurde entfernt. Die lokale Kopie wurde gelöscht.");

/// <summary>Zeile <c>itdesk.schema_info</c> (gleich aufgebaut bei allen Servern).</summary>
public sealed record SchemaInfo(int SchemaVersion, int MinClientSchema, string MinAppVersion, string RolePrefix)
{
    public const string SelectSql = "SELECT schema_version, min_client_schema, min_app_version, role_prefix FROM itdesk.schema_info WHERE id = 1";

    public static async Task<SchemaInfo> ReadAsync(System.Data.Common.DbConnection conn, System.Data.Common.DbTransaction? tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = SelectSql;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new DataSourceSetupException("Das IT-Desk-Schema ist unvollständig (schema_info fehlt).");
        return new SchemaInfo(r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3));
    }

    /// <summary>Meldung, falls dieses Programm für die Datenbank zu alt ist; sonst null.</summary>
    public string? CheckClient(int clientSchema)
    {
        if (MinClientSchema > clientSchema)
            return "Diese Datenbank erfordert eine neuere IT-Desk-Version. Bitte IT-Desk aktualisieren (Hilfe → Nach Updates suchen).";
        if (ServerDataSource.ClientVersion is { } cv && AppVersion.TryParse(cv, out var client)
            && AppVersion.TryParse(MinAppVersion, out var min) && client < min)
            return $"Diese Datenbank erfordert IT-Desk {min} oder neuer (installiert: {client}). Bitte IT-Desk aktualisieren (Hilfe → Nach Updates suchen).";
        return null;
    }
}

/// <summary>Einrichtung eines Servertyps (Prüfen, Einrichten, Skript für den DBA).</summary>
public interface IServerProvider
{
    ServerKind Kind { get; }

    /// <summary>Üblicher Name des Einrichtungskontos (z. B. <c>postgres</c>, <c>sa</c>).</summary>
    string SetupAccount { get; }

    /// <summary>Kurzbeschreibung der unterstützten Versionen für Oberfläche und Meldungen.</summary>
    string SupportedVersions { get; }

    /// <summary>Verbindung für eine Datenquelle (Pool, Dialekt, Fehlerübersetzung).</summary>
    ServerBackend CreateBackend(ServerProfile profile, string password, string applicationName);

    Task<ServerProbe> ProbeAsync(ServerProfile profile, string password, CancellationToken ct = default);

    Task SetupAsync(ServerProfile profile, string password, string? adminLogin, string? adminPassword,
        IProgress<string>? progress = null, CancellationToken ct = default);

    /// <summary>SQL-Skript für den DBA (enthält nie das Administrator-Passwort im Klartext).</summary>
    string GenerateScript(string database, string adminLogin, string adminPassword);

    /// <summary>Dateiendung/Filter-Beschreibung des Skripts.</summary>
    string ScriptFileName { get; }
}

/// <summary>Verfügbare Servertypen. Die Anbieter registrieren sich beim Programmstart.</summary>
public static class ServerProviders
{
    private static readonly Dictionary<ServerKind, IServerProvider> Map = [];

    public static void Register(IServerProvider provider)
    {
        lock (Map) Map[provider.Kind] = provider;
    }

    public static IServerProvider For(ServerKind kind)
    {
        lock (Map)
            return Map.TryGetValue(kind, out var p) ? p
                : throw new DataSourceException($"{ServerProfile.ProductName(kind)} wird in dieser Programmversion nicht unterstützt.");
    }

    public static bool IsAvailable(ServerKind kind)
    {
        lock (Map) return Map.ContainsKey(kind);
    }
}
