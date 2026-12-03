namespace ITDesk.Core;

/// <summary>
/// Eine geöffnete Datenquelle: <c>.itdesk</c>-Datei, später PostgreSQL oder SQL Server.
/// Alle Inhalte liegen in der Quelle verschlüsselt; die Implementierung entschlüsselt beim Laden.
/// </summary>
public interface IDataSource : IAsyncDisposable
{
    /// <summary>Anzeigename, z. B. Dateiname.</summary>
    string DisplayName { get; }

    /// <summary>Pfad oder Verbindungsziel.</summary>
    string Location { get; }

    Task<IReadOnlyList<Folder>> GetFoldersAsync(CancellationToken ct = default);
    Task<IReadOnlyList<Entry>> GetEntriesAsync(CancellationToken ct = default);

    /// <summary>Legt einen Ordner an oder aktualisiert ihn (Version wird erhöht).</summary>
    Task SaveFolderAsync(Folder folder, CancellationToken ct = default);

    /// <summary>Löscht einen Ordner samt Unterordnern und Einträgen (als Tombstone für den Sync).</summary>
    Task DeleteFolderAsync(Guid folderId, CancellationToken ct = default);

    Task SaveEntryAsync(Entry entry, PasswordChange password, CancellationToken ct = default);
    Task DeleteEntryAsync(Guid entryId, CancellationToken ct = default);

    /// <summary>Entschlüsselt das Passwort eines Eintrags erst bei Bedarf.</summary>
    Task<string?> GetPasswordAsync(Guid entryId, CancellationToken ct = default);
}

/// <summary>Falsches Master-Passwort oder manipulierte Datei.</summary>
public sealed class WrongPasswordException() : Exception("Das Master-Passwort ist falsch oder die Datei wurde verändert.");

/// <summary>Datei ist keine gültige IT-Desk-Datei.</summary>
public sealed class InvalidDataSourceException(string message) : Exception(message);
