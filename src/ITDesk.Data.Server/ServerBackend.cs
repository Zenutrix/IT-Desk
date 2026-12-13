using System.Data;
using System.Data.Common;

namespace ITDesk.Data.Server;

/// <summary>
/// Datenbankspezifischer Teil einer Team-Datenquelle: Verbindungen, SQL-Dialekt, Sperren, Abgleich-Marken,
/// Benutzerkonten und Fehlerübersetzung. Die gemeinsame Logik (Verschlüsselung, lokale Kopie, Abgleich, Konflikte)
/// steckt in <see cref="ServerDataSource"/>. Alle SQL-Texte nutzen benannte Parameter mit <c>@</c>.
/// </summary>
public abstract class ServerBackend : IAsyncDisposable
{
    protected ServerBackend(ServerProfile profile) => Profile = profile;

    public ServerProfile Profile { get; }

    /// <summary>Schema-Stand, den dieser Client dem Server meldet (Versionssperre).</summary>
    public abstract int ClientSchema { get; }

    /// <summary>Schema-Stand, den dieses Programm erwartet.</summary>
    public abstract int CurrentSchema { get; }

    /// <summary>Öffnet eine Verbindung (inkl. Meldung des Schema-Stands an den Server).</summary>
    public abstract Task<DbConnection> OpenAsync(CancellationToken ct);

    /// <summary>Neues Passwort für künftige Verbindungen (nach „Passwort ändern“).</summary>
    public abstract Task ChangePasswordAsync(string newPassword);

    // ---- Dialekt ----

    /// <summary>Ausdruck für den angemeldeten Datenbankbenutzer.</summary>
    public abstract string CurrentUser { get; }

    /// <summary>Ausdruck für den aktuellen Zeitpunkt (mit Zeitzone).</summary>
    public abstract string Now { get; }

    /// <summary>Liefert <c>true</c>, wenn das IT-Desk-Schema existiert.</summary>
    public abstract string SchemaExistsSql { get; }

    /// <summary>Liefert <c>true</c>, wenn das Konto Server-/Datenbank-Eigentümerrechte hat (Anmeldung damit unerwünscht).</summary>
    public abstract string PrivilegedSql { get; }

    /// <summary>Liefert <c>true</c>, wenn der Benutzer IT-Desk-Administrator ist.</summary>
    public abstract string IsAdminSql { get; }

    /// <summary>Trägt eine Verbindung in das Protokoll ein (Parameter <c>@item</c>: ID der Sitzung).</summary>
    public abstract string LogConnectionSql { get; }

    /// <summary>Sicherung protokollieren (Parameter @kind: backup oder restore; nur Administratoren).</summary>
    public abstract string LogBackupSql { get; }

    /// <summary>Ausgang einer Sicherung protokollieren (Parameter @kind: backup oder restore, @ok; nur Administratoren).</summary>
    public abstract string LogBackupResultSql { get; }

    /// <summary>Höchstalter der Offline-Kopien setzen (Parameter @days, NULL = unbegrenzt; nur Administratoren).</summary>
    public abstract string SetOfflinePolicySql { get; }
    public abstract string SetPasswordManagerPolicySql { get; }

    /// <summary>SELECT der Spalten id, parent, kind, version, updated_at, deleted, data, secret, otp einer Tabelle (ohne WHERE).</summary>
    public abstract string SelectRowsSql(string table);

    /// <summary>Einfügen, falls die ID noch nicht existiert (0 betroffene Zeilen sonst).</summary>
    public abstract string InsertRowSql(string table);

    /// <summary>Bedingung „seit Marke @x geändert“ für den inkrementellen Abruf.</summary>
    public abstract string ChangedSinceSql { get; }

    /// <summary>Wert für den Parameter @x aus einer gespeicherten Marke.</summary>
    public abstract object MarkerValue(string marker);

    /// <summary>Löscht (vormerkend) alles unterhalb von Ordner @id, außer @id selbst.</summary>
    public abstract string DeleteSubtreeSql { get; }

    /// <summary>
    /// Liefert (Spalte 0) die Ordner, die der angemeldete Benutzer wegen einer Ordnerberechtigung sehen, aber nicht ändern darf.
    /// </summary>
    public abstract string ReadOnlyFoldersSql { get; }

    /// <summary>Kodierung des Protokollinhalts in der Hash-Kette (<see cref="AuditChain"/>).</summary>
    public abstract System.Text.Encoding AuditEncoding { get; }

    /// <summary>Isolationsstufe für einen konsistenten Abruf aller Tabellen.</summary>
    public abstract IsolationLevel SnapshotIsolation { get; }

    // ---- Sperren und Abgleich ----

    /// <summary>Transaktionsgebundene Sperre auf den Team-Schlüssel (geteilt beim Schreiben, exklusiv beim Schlüsselwechsel).</summary>
    public abstract Task LockVaultAsync(DbConnection conn, DbTransaction tx, bool exclusive, CancellationToken ct);

    /// <summary>
    /// Abgleich-Marke, bevor der Abruf liest: Alles, was danach (oder in noch laufenden Transaktionen) geändert wird,
    /// hat eine Marke ≥ diesem Wert und wird beim nächsten Abruf erneut geholt.
    /// </summary>
    public abstract Task<string> SyncMarkerAsync(DbConnection conn, DbTransaction? tx, CancellationToken ct);

    /// <summary>
    /// Wartet auf Änderungen anderer (PostgreSQL: LISTEN/NOTIFY, SQL Server: kurzes Abfragen) und ruft
    /// <paramref name="changed"/> auf. Kehrt nur über eine Ausnahme oder Abbruch zurück.
    /// </summary>
    public abstract Task WatchAsync(DbConnection conn, Action changed, CancellationToken ct);

    // ---- Benutzerkonten ----

    public abstract Task CreateLoginAsync(DbConnection conn, DbTransaction tx, string login, string password, ServerRole role, CancellationToken ct);
    public abstract Task SetRoleAsync(DbConnection conn, DbTransaction tx, string login, ServerRole role, CancellationToken ct);
    public abstract Task SetPasswordAsync(DbConnection conn, DbTransaction tx, string login, string password, CancellationToken ct);
    public abstract Task DropLoginAsync(DbConnection conn, DbTransaction tx, string login, CancellationToken ct);
    public abstract Task SetOwnPasswordAsync(DbConnection conn, DbTransaction tx, string login, string currentPassword, string newPassword, CancellationToken ct);

    // ---- Fehler ----

    public abstract bool IsConnectionProblem(Exception ex);

    /// <summary>Anmeldung abgelehnt (z. B. Passwort inzwischen geändert).</summary>
    public abstract bool IsLoginRejected(Exception ex);

    /// <summary>Vom Server abgelehnte Anweisung (kein Verbindungsproblem) – die Zeile wird verworfen.</summary>
    public abstract bool IsServerError(Exception ex);

    public abstract Exception Translate(Exception ex);

    public abstract ValueTask DisposeAsync();

    // ---- Hilfen für gemeinsamen Code ----

    public static DbCommand Command(DbConnection conn, DbTransaction? tx, string sql)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd;
    }

    public static void Add(DbCommand cmd, string name, object? value, DbType type)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = type;
        p.Value = value ?? DBNull.Value;
        if (type == DbType.Binary) p.Size = -1;
        cmd.Parameters.Add(p);
    }

    public static async Task ExecAsync(DbConnection conn, DbTransaction? tx, string sql, CancellationToken ct)
    {
        await using var cmd = Command(conn, tx, sql);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static async Task<T> ScalarAsync<T>(DbConnection conn, DbTransaction? tx, string sql, CancellationToken ct)
    {
        await using var cmd = Command(conn, tx, sql);
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is T t ? t : (T)Convert.ChangeType(v!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }
}
