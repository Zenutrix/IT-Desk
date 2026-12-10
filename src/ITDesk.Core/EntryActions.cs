namespace ITDesk.Core;

/// <summary>Aktionen auf Einträgen für das Kontextmenü (Duplizieren, Ordner öffnen).</summary>
public static class EntryActions
{
    /// <summary>
    /// Kopie eines Eintrags im selben Ordner: neue Id, Name „… (Kopie)“, Version 0, kein Favorit.
    /// Passwort und OTP liegen getrennt verschlüsselt und müssen vom Aufrufer mitgespeichert werden.
    /// </summary>
    public static Entry Duplicate(Entry source)
    {
        var copy = source.Clone();
        copy.Id = Guid.CreateVersion7();
        copy.Name = $"{source.Name} (Kopie)";
        copy.Version = 0;
        copy.IsFavorite = false;
        var now = DateTimeOffset.UtcNow;
        copy.CreatedAt = now;
        copy.UpdatedAt = now;
        return copy;
    }

    /// <summary>Lässt sich der Eintrag als Sitzung öffnen? Zugangsdaten ohne Verbindung nicht.</summary>
    public static bool IsOpenable(ConnectionType type) => type != ConnectionType.Credential;

    /// <summary>Alle öffenbaren Einträge im Ordner und seinen Unterordnern, nach Name sortiert.</summary>
    public static IReadOnlyList<Entry> CollectOpenable(IEnumerable<Entry> entries, IEnumerable<Folder> folders, Guid folderId) =>
        CollectOpenable(entries, folders, [folderId]);

    /// <summary>Öffenbare Einträge mehrerer Ordner samt Unterordnern, jeder Eintrag einmal.</summary>
    public static IReadOnlyList<Entry> CollectOpenable(IEnumerable<Entry> entries, IEnumerable<Folder> folders, IReadOnlyCollection<Guid> folderIds)
    {
        var children = folders.Where(f => f.ParentId is not null).ToLookup(f => f.ParentId!.Value, f => f.Id);
        var inScope = new HashSet<Guid>();
        var queue = new Queue<Guid>(folderIds);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!inScope.Add(id)) continue; // Schutz gegen fehlerhafte Zyklen
            foreach (var child in children[id]) queue.Enqueue(child);
        }
        return entries
            .Where(e => e.FolderId is { } f && inScope.Contains(f) && IsOpenable(e.Type))
            .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
