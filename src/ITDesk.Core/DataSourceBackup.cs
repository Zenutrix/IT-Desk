using System.Security.Cryptography;
using System.Text;

namespace ITDesk.Core;

/// <summary>Was eine Sicherung bzw. Wiederherstellung kopiert hat.</summary>
/// <param name="Resumed">Beim Fortsetzen: Teile, die im Ziel schon lagen und unverändert blieben.</param>
/// <param name="Skipped">Beim Fortsetzen: Teile, die im Ziel inzwischen gelöscht oder geändert wurden und deshalb nicht
/// zurückgeholt wurden (samt allem, was darin liegt).</param>
public sealed record BackupResult(int Folders, int Entries, int SshKeys, int Attachments, int HighlightSets, int Resumed = 0, int Skipped = 0);

/// <summary>
/// Verschlüsselte Sicherung: kopiert den gesamten Inhalt einer Datenquelle (Ordner, Sitzungen samt Passwort und Einmalcode,
/// SSH-Schlüssel, Anhänge, Regelsets) in eine andere – für eine Sicherung in eine neue <c>.itdesk</c>-Datei mit eigenem
/// Passwort, für die Wiederherstellung von dort in eine leere Datenquelle (etwa einen neu eingerichteten Team-Server).
/// IDs bleiben erhalten, damit Verweise (Jump-Host, Schlüssel, Regelsets, Ordner) weiter stimmen. Deshalb muss das Ziel leer sein.
/// Nicht enthalten: Benutzer, Rollen und Ordnerberechtigungen eines Team-Servers sowie persönliche Einstellungen.
/// <para>
/// Ablauf, damit nichts halb geschieht: erst alles lesen und prüfen (fehlt ein Passwort, Schlüssel oder Anhang, wird nichts
/// geschrieben), dann schreiben. Ziele mit Bündelung (lokale Datei) schreiben alles in einer Transaktion. Ein Team-Server kann
/// das nicht; bricht dort die Verbindung ab, ergänzt <see cref="ResumeAsync"/> nur, was fehlt. Ob ein Fortsetzen überhaupt
/// in Frage kommt, entscheidet der Aufrufer anhand seines Vermerks (<see cref="RestoreJournal"/>), nicht anhand der IDs.
/// </para>
/// </summary>
public static class DataSourceBackup
{
    /// <summary>In ein leeres Ziel kopieren (Sicherung erstellen oder einspielen).</summary>
    public static Task<BackupResult> CopyAsync(IDataSource from, IDataSource to, IProgress<string>? progress = null, CancellationToken ct = default) =>
        CopyCoreAsync(from, to, resume: false, progress, ct);

    /// <summary>
    /// Ein unterbrochenes Einspielen vervollständigen: Nur Fehlendes wird angelegt. Was schon im Ziel liegt, bleibt, wie es ist –
    /// auch wenn es inzwischen jemand geändert hat. Was dort inzwischen gelöscht wurde, kommt nicht zurück. Das Ziel darf nur
    /// Teile genau dieser Sicherung enthalten.
    /// </summary>
    public static Task<BackupResult> ResumeAsync(IDataSource from, IDataSource to, IProgress<string>? progress = null, CancellationToken ct = default) =>
        CopyCoreAsync(from, to, resume: true, progress, ct);

    private static async Task<BackupResult> CopyCoreAsync(IDataSource from, IDataSource to, bool resume, IProgress<string>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);

        var folders = await from.GetFoldersAsync(ct);
        var entries = await from.GetEntriesAsync(ct);
        var keys = await from.GetSshKeysAsync(ct);
        var sets = await from.GetHighlightSetsAsync(ct);

        // 1. Ziel: leer – oder beim Fortsetzen ausschließlich Teile dieser Sicherung.
        var present = await PresentIdsAsync(to, folders, entries, keys, ct);
        if (present.Count > 0 && !resume) throw NotEmpty();
        foreach (var s in await to.GetHighlightSetsAsync(ct)) present.Add(s.Id);

        // 2. Alles lesen und prüfen, bevor etwas geschrieben wird.
        progress?.Report("Sicherung wird gelesen und geprüft …");
        var problems = new List<string>();
        var secrets = new Dictionary<Guid, SshKeySecret>();
        foreach (var key in keys)
        {
            if (await from.GetSshKeySecretAsync(key.Id, ct) is { } secret) secrets[key.Id] = secret;
            else problems.Add($"SSH-Schlüssel „{key.Name}“: privater Schlüssel nicht lesbar");
        }
        var passwords = new Dictionary<Guid, (string? Password, string? Otp)>();
        var docsOf = new Dictionary<Guid, IReadOnlyList<Attachment>>();
        var checkedCount = 0;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (checkedCount++ % 50 == 0) progress?.Report($"Prüfe Sitzungen {checkedCount} von {entries.Count} …");
            var password = entry.HasPassword ? await from.GetPasswordAsync(entry.Id, ct) : null;
            var otp = entry.HasOtp ? await from.GetOtpAsync(entry.Id, ct) : null;
            if (entry.HasPassword && password is null) problems.Add($"„{entry.Name}“: Passwort nicht lesbar");
            if (entry.HasOtp && otp is null) problems.Add($"„{entry.Name}“: Einmalcode nicht lesbar");
            passwords[entry.Id] = (password, otp);
            var docs = await from.GetAttachmentsAsync(entry.Id, ct);
            docsOf[entry.Id] = docs;
            // Inhalt nur prüfen, nicht behalten (Anhänge können groß sein); geschrieben wird er unten erneut gelesen.
            foreach (var doc in docs)
                if (await from.GetAttachmentContentAsync(doc.Id, ct) is null) problems.Add($"„{entry.Name}“: Anhang „{doc.Name}“ fehlt oder ist nicht lesbar");
        }
        if (problems.Count > 0)
            throw new InvalidOperationException("Die Daten sind unvollständig, deshalb wurde nichts geschrieben:\n• "
                + string.Join("\n• ", problems.Take(10)) + (problems.Count > 10 ? $"\n… und {problems.Count - 10} weitere" : ""));

        // 3. Schreiben – in einer Datei als eine Transaktion (ohne Commit wird beim Dispose alles verworfen).
        using var batch = (to as IBatchWrites)?.BeginBatch();
        // Team-Server: nicht jede Änderung einzeln senden, sondern am Ende in einem Vorgang.
        await using var deferral = (to as IDeferredSync)?.DeferSync();
        var resumed = 0;
        var skipped = new HashSet<Guid>();

        // Beim Fortsetzen: Vorhandenes nie überschreiben. Neu anlegen schlägt fehl, wenn das Objekt im Ziel inzwischen
        // gelöscht wurde (Team-Server: Löschvermerk) – dann bleibt es gelöscht.
        async Task<bool> WriteAsync(Guid id, Func<Task> save)
        {
            if (present.Contains(id))
            {
                resumed++;
                return false;
            }
            if (!resume)
            {
                await save();
                return true;
            }
            try
            {
                await save();
                return true;
            }
            catch (ConflictException)
            {
                skipped.Add(id);
                return false;
            }
        }

        progress?.Report($"Regelsets und SSH-Schlüssel ({sets.Count + keys.Count}) …");
        foreach (var set in sets)
        {
            set.Version = 0;
            await WriteAsync(set.Id, () => to.SaveHighlightSetAsync(set, ct));
        }
        foreach (var key in keys)
        {
            key.Version = 0;
            await WriteAsync(key.Id, () => to.SaveSshKeyAsync(key, secrets[key.Id], ct));
        }

        progress?.Report($"Ordner ({folders.Count}) …");
        foreach (var folder in ParentsFirst(folders))
        {
            // Liegt der Elternordner nicht (mehr) vor, gehört auch dieser nicht zurück.
            if (folder.ParentId is { } parent && skipped.Contains(parent))
            {
                skipped.Add(folder.Id);
                continue;
            }
            folder.Version = 0;
            await WriteAsync(folder.Id, () => to.SaveFolderAsync(folder, ct));
        }

        var attachments = 0;
        var done = 0;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (done++ % 50 == 0) progress?.Report($"Sitzungen {done} von {entries.Count} …");
            if (entry.FolderId is { } folderId && skipped.Contains(folderId))
            {
                skipped.Add(entry.Id);
                continue;
            }
            var (password, otp) = passwords[entry.Id];
            entry.Version = 0;
            // Ohne Passwort in der Sicherung heißt: ohne Passwort – nicht „unverändert“.
            await WriteAsync(entry.Id, () => to.SaveEntryAsync(entry,
                password is null ? PasswordChange.Clear : PasswordChange.Set(password),
                otp is null ? PasswordChange.Clear : PasswordChange.Set(otp), ct));
            if (skipped.Contains(entry.Id)) continue;

            var there = present.Contains(entry.Id) ? (await to.GetAttachmentsAsync(entry.Id, ct)).Select(a => a.Id).ToHashSet() : [];
            foreach (var doc in docsOf[entry.Id])
            {
                if (there.Contains(doc.Id))
                {
                    resumed++;
                    continue;
                }
                var content = await from.GetAttachmentContentAsync(doc.Id, ct)
                    ?? throw new InvalidOperationException($"„{entry.Name}“: Anhang „{doc.Name}“ ist während der Sicherung verschwunden.");
                doc.Version = 0;
                if (await WriteAsync(doc.Id, () => to.SaveAttachmentAsync(doc, content, ct))) attachments++;
            }
        }

        progress?.Report("Wird gespeichert …");
        batch?.Commit();
        if (deferral is not null) await deferral.CompleteAsync(ct);
        return new BackupResult(folders.Count, entries.Count, keys.Count, attachments, sets.Count, resumed, skipped.Count);
    }

    private static InvalidOperationException NotEmpty() =>
        new("Das Ziel ist nicht leer. Eine Sicherung lässt sich nur in eine leere Datenquelle einspielen, " +
            "damit nichts überschrieben oder doppelt angelegt wird.");

    /// <summary>
    /// IDs dessen, was im Ziel schon liegt. Etwas, das nicht aus dieser Sicherung stammt, heißt: Das Ziel hat eigene Daten –
    /// dann wird nichts angefasst, auch nicht beim Fortsetzen.
    /// </summary>
    private static async Task<HashSet<Guid>> PresentIdsAsync(IDataSource to, IReadOnlyList<Folder> folders,
        IReadOnlyList<Entry> entries, IReadOnlyList<SshKey> keys, CancellationToken ct)
    {
        var known = folders.Select(f => f.Id).Concat(entries.Select(e => e.Id)).Concat(keys.Select(k => k.Id)).ToHashSet();
        var present = (await to.GetFoldersAsync(ct)).Select(f => f.Id)
            .Concat((await to.GetEntriesAsync(ct)).Select(e => e.Id))
            .Concat((await to.GetSshKeysAsync(ct)).Select(k => k.Id))
            .ToHashSet();
        if (present.Any(id => !known.Contains(id))) throw NotEmpty();
        return present;
    }

    /// <summary>Liegt im Ziel ein Teil genau dieser Sicherung (und nichts anderes)? Nur zusammen mit einem Vermerk aussagekräftig.</summary>
    public static async Task<bool> IsPartialRestoreAsync(IDataSource from, IDataSource to, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        try
        {
            return (await PresentIdsAsync(to, await from.GetFoldersAsync(ct), await from.GetEntriesAsync(ct), await from.GetSshKeysAsync(ct), ct)).Count > 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Kennung einer Sicherungsdatei, ohne ihr Format zu ändern (gilt auch für ältere Sicherungen): Prüfsumme über ID, Version
    /// und Änderungszeit aller Teile. Jede Sicherung schreibt neue Zeitstempel – zwei Sicherungen derselben Quelle unterscheiden
    /// sich also, dieselbe Datei ergibt immer dieselbe Kennung. Enthält keine Inhalte.
    /// </summary>
    public static async Task<string> FingerprintAsync(IDataSource backup, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(backup);
        var lines = new List<string>();
        void Add(string kind, ItemBase item) => lines.Add(FormattableString.Invariant($"{kind}:{item.Id:N}:{item.Version}:{item.UpdatedAt.UtcTicks}"));
        foreach (var f in await backup.GetFoldersAsync(ct)) Add("f", f);
        foreach (var e in await backup.GetEntriesAsync(ct))
        {
            Add("e", e);
            foreach (var a in await backup.GetAttachmentsAsync(e.Id, ct)) Add("a", a);
        }
        foreach (var k in await backup.GetSshKeysAsync(ct)) Add("k", k);
        foreach (var s in await backup.GetHighlightSetsAsync(ct)) Add("h", s);
        lines.Sort(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))))[..32].ToLowerInvariant();
    }

    private static List<Folder> ParentsFirst(IReadOnlyList<Folder> folders)
    {
        var byParent = folders.ToLookup(f => f.ParentId);
        var ids = folders.Select(f => f.Id).ToHashSet();
        var result = new List<Folder>(folders.Count);
        var queue = new Queue<Folder>(folders.Where(f => f.ParentId is not { } p || !ids.Contains(p)));
        while (queue.TryDequeue(out var f))
        {
            result.Add(f);
            foreach (var c in byParent[f.Id]) queue.Enqueue(c);
        }
        // Zyklen (sollte es nicht geben) trotzdem mitnehmen
        result.AddRange(folders.Where(f => !result.Contains(f)));
        return result;
    }
}
