using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;

namespace ITDesk.Data.Server;

/// <summary>Woran ein Lauf des Backup-Dienstes gescheitert ist. Feste Werte statt Freitext, siehe <see cref="BackupStatusReport"/>.</summary>
public enum BackupProblem
{
    None,
    /// <summary>Die Datenbank ließ sich nicht sichern (Anmeldung, Rechte, pg_dump, BACKUP DATABASE).</summary>
    Dump,
    /// <summary>Gesichert, aber mindestens ein Ablageort war nicht erreichbar.</summary>
    Targets,
    Other,
}

/// <summary>
/// Schreibt das Ergebnis eines Laufs des Backup-Dienstes in <c>itdesk.backup_status</c> (PostgreSQL ab Schema 12,
/// SQL Server ab Schema 11). Clients lesen je Auftrag die neueste Zeile beim Abgleich und melden Probleme allen Benutzern
/// (<see cref="ServerDataSource.BackupServiceAlert"/>).
/// <para>
/// Zero-Knowledge: Der Dienst hat keinen Team-Schlüssel und kann nicht verschlüsseln. Deshalb landen nur die zufällige
/// Auftrags-ID, Zeitpunkte und eine feste Fehlerart in der Datenbank – nie Auftragsnamen, Hosts, Pfade oder Fehlertexte.
/// Die Einzelheiten stehen nur im Verlauf des Dienstes auf dem Server.
/// </para>
/// </summary>
public static partial class BackupStatusReport
{
    /// <summary>So viele Zeilen bleiben stehen; ältere löscht der Dienst bei jedem Lauf.</summary>
    public const int Keep = 500;

    [GeneratedRegex("^[a-z0-9]{1,40}$")]
    private static partial Regex JobIdPattern();

    public static bool IsValidJobId(string? id) => id is not null && JobIdPattern().IsMatch(id);

    internal static string Code(BackupProblem problem) => problem switch
    {
        BackupProblem.None => "",
        BackupProblem.Dump => "dump",
        BackupProblem.Targets => "targets",
        _ => "other",
    };

    internal static BackupProblem Parse(string code) => code switch
    {
        "" => BackupProblem.None,
        "dump" => BackupProblem.Dump,
        "targets" => BackupProblem.Targets,
        _ => BackupProblem.Other,
    };

    public static async Task WriteAsync(DbConnection conn, string jobId, BackupProblem problem, int failedTargets, DateTimeOffset at,
        DateTimeOffset? nextDue, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conn);
        if (!IsValidJobId(jobId)) throw new ArgumentException("Auftrags-ID ungültig (nur a–z und 0–9).", nameof(jobId));
        await using (var cmd = ServerBackend.Command(conn, null,
            "INSERT INTO itdesk.backup_status(at, job, ok, problem, failed_targets, next_due) VALUES (@at, @job, @ok, @problem, @failed, @next)"))
        {
            // Npgsql verlangt für timestamptz UTC.
            ServerBackend.Add(cmd, "at", at.ToUniversalTime(), DbType.DateTimeOffset);
            ServerBackend.Add(cmd, "job", jobId, DbType.String);
            ServerBackend.Add(cmd, "ok", problem == BackupProblem.None, DbType.Boolean);
            ServerBackend.Add(cmd, "problem", Code(problem), DbType.String);
            ServerBackend.Add(cmd, "failed", Math.Clamp(failedTargets, 0, 100), DbType.Int32);
            ServerBackend.Add(cmd, "next", nextDue?.ToUniversalTime(), DbType.DateTimeOffset);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var prune = ServerBackend.Command(conn, null,
            "DELETE FROM itdesk.backup_status WHERE id < (SELECT MAX(id) FROM itdesk.backup_status) - @keep"))
        {
            ServerBackend.Add(prune, "keep", (long)Keep, DbType.Int64);
            await prune.ExecuteNonQueryAsync(ct);
        }
    }
}
