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

    /// <summary>Verbindungszustand (lokale Datei, mit Datenbank verbunden, offline …).</summary>
    DataSourceState State { get; }

    /// <summary>Lokale Änderungen, die noch nicht mit der Datenbank abgeglichen sind.</summary>
    int PendingChanges { get; }

    /// <summary>Wird ausgelöst, wenn sich <see cref="State"/> oder <see cref="PendingChanges"/> ändert (beliebiger Thread).</summary>
    event Action? StateChanged;

    /// <summary>Andere Benutzer haben Daten geändert; die Oberfläche sollte neu laden (beliebiger Thread). Lokale Dateien lösen es nie aus.</summary>
    event Action? RemoteChanged;

    Task<IReadOnlyList<Folder>> GetFoldersAsync(CancellationToken ct = default);
    Task<IReadOnlyList<Entry>> GetEntriesAsync(CancellationToken ct = default);

    /// <summary>Legt einen Ordner an oder aktualisiert ihn (Version wird erhöht).</summary>
    Task SaveFolderAsync(Folder folder, CancellationToken ct = default);

    /// <summary>Löscht einen Ordner samt Unterordnern und Einträgen (als Tombstone für den Sync).</summary>
    Task DeleteFolderAsync(Guid folderId, CancellationToken ct = default);

    /// <param name="otp">Änderung am OTP-Geheimnis (otpauth-URI); Standard = unverändert.</param>
    Task SaveEntryAsync(Entry entry, PasswordChange password, PasswordChange otp = default, CancellationToken ct = default);
    Task DeleteEntryAsync(Guid entryId, CancellationToken ct = default);

    /// <summary>Entschlüsselt das Passwort eines Eintrags erst bei Bedarf.</summary>
    Task<string?> GetPasswordAsync(Guid entryId, CancellationToken ct = default);

    /// <summary>Entschlüsselt das OTP-Geheimnis (otpauth-URI) eines Eintrags erst bei Bedarf.</summary>
    Task<string?> GetOtpAsync(Guid entryId, CancellationToken ct = default);

    // ---- Gemeinsame Bibliothek (für alle Benutzer der Datenquelle) ----

    Task<IReadOnlyList<SshKey>> GetSshKeysAsync(CancellationToken ct = default);

    /// <param name="secret">Privater Schlüssel + Passphrase; null = unverändert (nur Name/Kommentar ändern).</param>
    Task SaveSshKeyAsync(SshKey key, SshKeySecret? secret, CancellationToken ct = default);
    Task DeleteSshKeyAsync(Guid keyId, CancellationToken ct = default);
    Task<SshKeySecret?> GetSshKeySecretAsync(Guid keyId, CancellationToken ct = default);

    // ---- Anhänge (Dokumente an Sitzungen) ----

    Task<IReadOnlyList<Attachment>> GetAttachmentsAsync(Guid entryId, CancellationToken ct = default);

    /// <param name="content">Inhalt (höchstens <see cref="Attachment.MaxBytes"/>); null = unverändert (nur umbenennen).</param>
    Task SaveAttachmentAsync(Attachment attachment, byte[]? content, CancellationToken ct = default);

    /// <summary>Entschlüsselt den Inhalt erst bei Bedarf; null, wenn der Anhang nicht (mehr) existiert.</summary>
    Task<byte[]?> GetAttachmentContentAsync(Guid attachmentId, CancellationToken ct = default);
    Task DeleteAttachmentAsync(Guid attachmentId, CancellationToken ct = default);

    Task<IReadOnlyList<HighlightSet>> GetHighlightSetsAsync(CancellationToken ct = default);
    Task SaveHighlightSetAsync(HighlightSet set, CancellationToken ct = default);
    Task DeleteHighlightSetAsync(Guid setId, CancellationToken ct = default);
}

public enum DataSourceState
{
    /// <summary>Lokale Datei – keine Datenbankverbindung nötig.</summary>
    Local,
    /// <summary>Mit der Datenbank verbunden.</summary>
    Online,
    /// <summary>Datenbank nicht erreichbar; es wird mit dem lokalen Cache gearbeitet.</summary>
    Offline,
    /// <summary>Verbindung wird aufgebaut.</summary>
    Connecting,
}

/// <summary>Falsches Master-Passwort oder manipulierte Datei.</summary>
public sealed class WrongPasswordException(string message = "Das Master-Passwort ist falsch oder die Datei wurde verändert.") : Exception(message);

/// <summary>Der Datensatz wurde inzwischen von jemand anderem geändert oder gelöscht (optimistische Sperre).</summary>
public sealed class ConflictException(string message) : Exception(message);

/// <summary>Server-Datenquelle: Verbindung, Anmeldung oder Berechtigung fehlgeschlagen (Meldung ist für Benutzer formuliert).</summary>
public class DataSourceException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Die Datenquelle (Datei oder Team-Datenbank) verlangt eine neuere IT-Desk-Version. Die Oberfläche bietet dann direkt
/// die Update-Suche an.
/// </summary>
public sealed class ClientTooOldException(string message, string? requiredVersion = null) : DataSourceException(message)
{
    /// <summary>Mindestens nötige Programmversion, falls bekannt (z. B. „1.4.0“).</summary>
    public string? RequiredVersion { get; } = requiredVersion;
}

/// <summary>Datei ist keine gültige IT-Desk-Datei.</summary>
public sealed class InvalidDataSourceException(string message) : Exception(message);

/// <summary>
/// Datenquelle, die viele Änderungen in einem Schreibvorgang bündeln kann (z. B. beim Import tausender Einträge).
/// Ohne Bündelung schreibt die lokale Datei jede Änderung einzeln auf die Platte.
/// </summary>
public interface IBatchWrites
{
    /// <summary>Bündel beginnen. <see cref="IWriteBatch.Commit"/> schreibt alles; ohne Commit wird beim Dispose alles verworfen.</summary>
    IWriteBatch BeginBatch();
}

/// <summary>
/// Datenquellen, die jede Änderung sofort einzeln übertragen (Team-Server), können das für viele Änderungen am Stück
/// zurückhalten und am Ende in einem Vorgang senden – etwa beim Einspielen einer Sicherung oder beim Import.
/// Anders als <see cref="IBatchWrites"/> wird nichts verworfen: Ohne Abschluss bleiben die Änderungen in der lokalen Kopie
/// vorgemerkt und gehen mit dem nächsten Abgleich raus.
/// </summary>
public interface IDeferredSync
{
    /// <summary>Übertragen zurückhalten, bis das Ergebnis abgeschlossen oder freigegeben wird.</summary>
    ISyncDeferral DeferSync();
}

/// <summary>Zurückgehaltener Abgleich. Dispose beendet das Zurückhalten und stößt den Abgleich im Hintergrund an.</summary>
public interface ISyncDeferral : IAsyncDisposable
{
    /// <summary>
    /// Alles Vorgemerkte jetzt senden. Kam nicht alles an, wirft es <see cref="SyncIncompleteException"/>: Offline bleibt
    /// es vorgemerkt, vom Server Abgelehntes ist verworfen. Ein Aufrufer darf dann keinen vollständigen Erfolg melden.
    /// </summary>
    Task CompleteAsync(CancellationToken ct = default);
}

/// <summary>Beim Abschluss eines zurückgehaltenen Abgleichs kam nicht alles beim Server an.</summary>
public sealed class SyncIncompleteException(string message, Exception? inner = null) : DataSourceException(message, inner);

/// <summary>Ein offenes Bündel von Änderungen.</summary>
public interface IWriteBatch : IDisposable
{
    void Commit();
}
