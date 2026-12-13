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
/// <param name="Fingerprint">Fingerabdruck des Signaturschlüssels (nur bei Administratoren, sobald sie einen haben).</param>
/// <param name="ConfirmedAdmin">Steht im geprüften Administrator-Log (darf Schlüssel bestätigen und wechseln).</param>
/// <param name="PostQuantum">Team-Schlüssel für diesen Benutzer quantensicher (X25519 + ML-KEM-768) verpackt.</param>
public sealed record ServerUser(string Login, string? DisplayName, ServerRole Role, bool MustChangePassword, DateTimeOffset CreatedAt, string CreatedBy,
    string? Fingerprint = null, bool ConfirmedAdmin = false, bool PostQuantum = false);

/// <summary>Mitglied einer Ordnerberechtigung: darf den Ordner sehen und – mit <see cref="CanEdit"/> und passender Rolle – ändern.</summary>
public sealed record FolderAclMember(string Login, bool CanEdit);

/// <summary>
/// Eingeschränkter Ordner: Er und alles darunter ist nur für die <see cref="Members"/> sichtbar (Administratoren sehen immer alles).
/// Keine Mitglieder = nur Administratoren.
/// </summary>
public sealed record FolderAcl(Guid FolderId, IReadOnlyList<FolderAclMember> Members, DateTimeOffset UpdatedAt, string UpdatedBy)
{
    /// <summary>Gruppen, die den Ordner sehen (und mit <see cref="FolderAclGroup.CanEdit"/> ändern) dürfen.</summary>
    public IReadOnlyList<FolderAclGroup> Groups { get; init; } = [];
}

/// <summary>Freigabe eines eingeschränkten Ordners für eine Gruppe.</summary>
public sealed record FolderAclGroup(Guid GroupId, bool CanEdit);

/// <summary>
/// Benutzergruppe für Ordnerberechtigungen. Der Name ist auf dem Server mit dem Team-Schlüssel verschlüsselt;
/// <see cref="Name"/> ist <c>null</c>, wenn er sich nicht entschlüsseln ließ (z. B. nach einem Schlüsselwechsel durch eine alte Version).
/// </summary>
public sealed record ServerGroup(Guid Id, string? Name, IReadOnlyList<string> Members, DateTimeOffset UpdatedAt, string UpdatedBy);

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
/// <param name="SchemaVersion">Schema-Stand der eingerichteten Datenbank (0, wenn IT-Desk dort noch nicht eingerichtet ist).</param>
public sealed record ServerProbe(ServerStatus Status, string ServerVersion, bool CanSetUp, bool IsSuperuser, string? Hint, int SchemaVersion = 0);

/// <summary>
/// Der Backup-Dienst meldet ein Problem: Die letzte Sicherung ist fehlgeschlagen, oder der nächste geplante Lauf ist seit
/// Stunden überfällig (<paramref name="Overdue"/>; Dienst läuft vermutlich nicht mehr).
/// </summary>
public sealed record BackupServiceAlert(long Id, DateTimeOffset At, BackupProblem Problem, int FailedTargets, bool Overdue, int AffectedJobs = 1);

/// <summary>Ein anderer Administrator hat eine Sicherung gezogen oder eingespielt.</summary>
public sealed record BackupAlert(long Id, DateTimeOffset At, string Login, bool IsRestore);

/// <summary>
/// Die lokale Kopie war länger offline, als die Richtlinie erlaubt. Ohne vorgemerkte Änderungen wurde sie gelöscht; mit
/// vorgemerkten bleibt sie gesperrt erhalten, bis die Änderungen beim nächsten Verbinden übertragen sind.
/// </summary>
public sealed class OfflineCopyExpiredException(int days, int unsent = 0)
    : DataSourceException(unsent == 0
        ? $"Die lokale Kopie war länger als {days} Tag(e) ohne Verbindung zum Server und wurde deshalb gelöscht. Verbinde dich mit dem Server, um weiterzuarbeiten."
        : $"Die lokale Kopie war länger als {days} Tag(e) ohne Verbindung zum Server und ist deshalb gesperrt. Deine {unsent} noch nicht übertragene(n) Änderung(en) bleiben erhalten und werden beim nächsten Verbinden übertragen. Verbinde dich mit dem Server, um weiterzuarbeiten.")
{
    /// <summary>Die Kopie blieb gesperrt erhalten, weil sie noch nicht übertragene Änderungen enthält.</summary>
    public bool KeptUnsentChanges { get; } = unsent > 0;
}

/// <summary>Eine Schema-Änderung, wie sie der Aktualisierungs-Assistent anzeigt.</summary>
/// <param name="LocksOutOlderClients">Nach dieser Änderung können ältere IT-Desk-Versionen nicht mehr arbeiten.</param>
public sealed record SchemaChange(int Version, string Text, bool LocksOutOlderClients = false);

/// <summary>Die Datenbank hat einen älteren Schema-Stand und muss mit dem Einrichtungskonto aktualisiert werden.</summary>
public sealed class SchemaOutdatedException(int serverVersion, int requiredVersion)
    : DataSourceException("Die Datenbank muss einmal aktualisiert werden, bevor diese IT-Desk-Version damit arbeiten kann.")
{
    public int ServerVersion { get; } = serverVersion;
    public int RequiredVersion { get; } = requiredVersion;
}

/// <summary>Server erreichbar, aber IT-Desk ist in dieser Datenbank (noch) nicht eingerichtet.</summary>
public sealed class ServerNotSetUpException(string message) : DataSourceException(message);

/// <summary>Einrichtung oder Aktualisierung des Schemas nicht möglich.</summary>
public sealed class DataSourceSetupException(string message) : DataSourceException(message);

/// <summary>Der Zugang des Benutzers zu dieser Datenquelle wurde entfernt (lokaler Cache wird gelöscht).</summary>
public sealed class AccessRevokedException() : DataSourceException("Dein Zugang zu dieser Datenquelle wurde entfernt. Die lokale Kopie wurde gelöscht.");

/// <summary>
/// Der Team-Schlüssel auf dem Server ist nicht über die Schlüsselkette bestätigt: Entweder wurde die Datenbank neu
/// eingerichtet, oder jemand mit Zugriff auf die Datenbank hat einen eigenen Schlüssel untergeschoben.
/// </summary>
public sealed class TeamKeyChangedException(string? message = null) : DataSourceException(message ??
    "Der Team-Schlüssel auf dem Server hat sich geändert, ohne dass ein Administrator ihn nachvollziehbar gewechselt hat. " +
    "Das passiert, wenn die Datenbank neu eingerichtet wurde – oder wenn jemand mit Zugriff auf die Datenbank einen eigenen Schlüssel untergeschoben hat. " +
    "IT-Desk verbindet sich deshalb nicht.")
{
    /// <summary>Meldung, wenn das Administrator-Log nicht zum gemerkten Stand passt.</summary>
    public static TeamKeyChangedException AdminsChanged() => new(
        "Die Liste der Administratoren auf dem Server passt nicht zu dem, was dieser Rechner zuletzt geprüft hat. " +
        "Das passiert, wenn die Datenbank neu eingerichtet wurde – oder wenn jemand mit Zugriff auf die Datenbank sie verändert hat. " +
        "IT-Desk verbindet sich deshalb nicht.");
}

/// <summary>
/// Datenquelle aus einer Version vor dem Administrator-Log: Der erste Administrator muss die Benutzer, deren Schlüssel er
/// bestätigen soll, einmal ausdrücklich bestätigen (<c>confirmedUsers</c>). Sonst könnte ein Datenbankbetreiber Log und Kette
/// leeren und eine eigene Zeile unterschieben, die ein neuer Rechner ungefragt bestätigen würde.
/// </summary>
public sealed class StartTrustRequiredException(IReadOnlyList<string> logins) : DataSourceException(
    "Diese Datenquelle stammt aus einer älteren IT-Desk-Version. Als erster Administrator bestätigst du jetzt einmalig, wer Zugang hat. " +
    "Prüf die Liste genau: Kennst du einen Namen nicht, bestätige nicht und kläre das zuerst.")
{
    /// <summary>Benutzer, deren Schlüssel bestätigt würden (ohne das eigene Konto).</summary>
    public IReadOnlyList<string> Logins { get; } = logins;
}

/// <summary>
/// Der Server lehnt das abgeleitete Login ab. Entweder ist das Passwort falsch, oder das Konto stammt aus einer älteren
/// IT-Desk-Version und meldet sich noch mit dem Passwort selbst an. Die Umstellung schickt das Passwort einmal an den
/// Datenbankserver – deshalb nur nach ausdrücklicher Bestätigung (<c>allowLegacyLogin</c>), nie automatisch.
/// </summary>
public sealed class LegacyLoginException() : DataSourceException(
    "Der Server lehnt die Anmeldung ab. Entweder ist das Passwort falsch, oder dein Konto stammt aus einer älteren IT-Desk-Version " +
    "und muss einmalig umgestellt werden.");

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
    public string? CheckClient(int clientSchema) => ClientTooOld(clientSchema)?.Message;

    /// <summary>
    /// Fehler, falls dieses Programm für die Datenbank zu alt ist (Schema-Stand unter <c>min_client_schema</c> oder Version
    /// unter <c>min_app_version</c>); sonst null. Ein neuerer <c>schema_version</c> allein sperrt nicht (Expand-Phase).
    /// </summary>
    public ClientTooOldException? ClientTooOld(int clientSchema)
    {
        AppVersion? min = AppVersion.TryParse(MinAppVersion, out var m) ? m : null;
        AppVersion? client = ServerDataSource.ClientVersion is { } cv && AppVersion.TryParse(cv, out var c) ? c : null;
        var versionTooOld = min is { } mv && client is { } cl && !cl.MeetsMinimum(mv);
        if (MinClientSchema <= clientSchema && !versionTooOld) return null;

        // Schema-Sperre ohne passende Mindestversion: Versionsnummer nur nennen, wenn sie über der installierten liegt.
        var required = min is { } r && (client is not { } i || !i.MeetsMinimum(r)) ? r.ToString() : null;
        var message = required is not null
            ? $"Diese Datenbank erfordert IT-Desk {required} oder neuer (installiert: {client?.ToString() ?? "unbekannt"}). Bitte IT-Desk aktualisieren (Hilfe → Nach Updates suchen)."
            : "Diese Datenbank erfordert eine neuere IT-Desk-Version. Bitte IT-Desk aktualisieren (Hilfe → Nach Updates suchen).";
        return new ClientTooOldException(message, required);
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

    /// <summary>Beschreibung jeder Schema-Änderung ab Stand 2 (für den Aktualisierungs-Assistenten).</summary>
    IReadOnlyList<SchemaChange> SchemaChanges { get; }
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
