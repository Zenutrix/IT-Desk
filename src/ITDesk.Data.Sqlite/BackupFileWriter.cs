using ITDesk.Core;

namespace ITDesk.Data.Sqlite;

/// <summary>
/// Sicherung als eigene, passwortgeschützte <c>.itdesk</c>-Datei schreiben. Erst in eine temporäre Datei mit eindeutigem
/// Namen daneben, dann umbenennen: Eine abgebrochene Sicherung zerstört keine ältere gleichen Namens, und eine Datei, die
/// zufällig so heißt wie früher die temporäre (<c>….itdesk.tmp</c>), bleibt unangetastet.
/// </summary>
public static class BackupFileWriter
{
    public static async Task<BackupResult> WriteAsync(IDataSource source, string path, string password,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrEmpty(path);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            BackupResult result;
            await using (var target = await ItDeskFile.CreateAsync(temp, password))
                result = await DataSourceBackup.CopyAsync(source, target, progress, ct);
            File.Move(temp, path, overwrite: true);
            return result;
        }
        catch
        {
            TryDelete(temp); // nur die eigene
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            // SQLite-Begleitdateien, falls die Datei mitten im Schreiben aufgegeben wurde
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
                if (File.Exists(path + suffix)) File.Delete(path + suffix);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
