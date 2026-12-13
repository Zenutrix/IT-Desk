namespace ITDesk.Core;

/// <summary>Vermerk: Diese Sicherung wird gerade in dieses Ziel eingespielt (lokal gespeichert, nie in der Datenquelle).</summary>
/// <param name="Backup">Kennung der Sicherungsdatei (<see cref="DataSourceBackup.FingerprintAsync"/>).</param>
/// <param name="Target">Ziel (<see cref="IDataSource.Location"/>).</param>
public sealed record RestoreMark(string Backup, string Target, DateTimeOffset StartedAt);

/// <summary>
/// Merkt sich auf diesem Rechner, welches Einspielen begonnen und nicht beendet wurde. Nur dann bietet IT-Desk an, ein nicht
/// leeres Ziel zu vervollständigen – gleiche IDs allein reichen dafür nicht. Vermerke gelten für genau eine Sicherung und genau
/// ein Ziel und verfallen nach <see cref="MaxAge"/>.
/// </summary>
public static class RestoreJournal
{
    /// <summary>So lange gilt ein Vermerk. Danach hat vermutlich längst jemand mit dem Ziel gearbeitet.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    public static void Begin(List<RestoreMark> marks, string backup, string target, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(marks);
        Complete(marks, backup, target);
        marks.Add(new RestoreMark(backup, Normalize(target), now));
    }

    public static void Complete(List<RestoreMark> marks, string backup, string target)
    {
        ArgumentNullException.ThrowIfNull(marks);
        var t = Normalize(target);
        marks.RemoveAll(m => m.Backup == backup && m.Target == t);
    }

    /// <summary>Gibt es einen gültigen Vermerk? Veraltete werden dabei entfernt.</summary>
    public static bool IsPending(List<RestoreMark> marks, string backup, string target, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(marks);
        marks.RemoveAll(m => now - m.StartedAt > MaxAge || m.StartedAt - now > TimeSpan.FromDays(1));
        var t = Normalize(target);
        return marks.Any(m => m.Backup == backup && m.Target == t);
    }

    /// <summary>Pfade unter Windows ohne Rücksicht auf Groß-/Kleinschreibung; Server-Adressen ebenso.</summary>
    private static string Normalize(string target) => (target ?? "").Trim().ToLowerInvariant();
}
