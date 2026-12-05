namespace ITDesk.Core;

/// <summary>Verweis auf einen Baumknoten für Mehrfachauswahl: Eintrag (Elternteil = Ordner) oder Ordner (Elternteil = übergeordneter Ordner).</summary>
public readonly record struct TreeItemRef(Guid Id, bool IsFolder, Guid? ParentId);

/// <summary>Regeln für Verschieben per Drag &amp; Drop und für Aktionen auf mehreren markierten Knoten.</summary>
public static class TreeMoves
{
    /// <summary>
    /// Darf der Ordner unter <paramref name="targetParentId"/> (null = oberste Ebene) gehängt werden?
    /// Nicht in sich selbst und nicht in einen seiner Unterordner.
    /// </summary>
    public static bool CanMoveFolder(IEnumerable<Folder> folders, Guid folderId, Guid? targetParentId)
    {
        var parents = folders.ToDictionary(f => f.Id, f => f.ParentId);
        var seen = new HashSet<Guid>();
        for (var id = targetParentId; id is { } current; id = parents.GetValueOrDefault(current))
        {
            if (current == folderId) return false;
            if (!seen.Add(current)) break; // Schutz gegen fehlerhafte Zyklen
        }
        return true;
    }

    /// <summary>
    /// Nur die obersten markierten Knoten: Was in einem ebenfalls markierten Ordner liegt, wird mit diesem
    /// verschoben bzw. gelöscht und fällt heraus. Reihenfolge bleibt, Doppelte entfallen.
    /// </summary>
    public static IReadOnlyList<Guid> TopLevelSelection(IEnumerable<TreeItemRef> selected, IEnumerable<Folder> folders)
    {
        var items = selected.ToList();
        var selectedFolders = items.Where(i => i.IsFolder).Select(i => i.Id).ToHashSet();
        var parents = folders.ToDictionary(f => f.Id, f => f.ParentId);
        var result = new List<Guid>();
        var added = new HashSet<Guid>();
        foreach (var item in items)
        {
            if (!added.Add(item.Id)) continue;
            if (!HasSelectedAncestor(item.ParentId, selectedFolders, parents)) result.Add(item.Id);
        }
        return result;
    }

    /// <summary>Reihenfolge unter Geschwistern: selbst gewählte Position zuerst, der Rest alphabetisch dahinter.</summary>
    public static IOrderedEnumerable<T> Ordered<T>(IEnumerable<T> siblings, IComparer<string> names) where T : ItemBase =>
        siblings.OrderBy(s => s.SortOrder is null ? 1 : 0).ThenBy(s => s.SortOrder ?? 0).ThenBy(s => s.Name, names);

    /// <summary>
    /// Neue Reihenfolge nach dem Ablegen: <paramref name="moving"/> (in ihrer bisherigen Reihenfolge) wird vor bzw. hinter
    /// <paramref name="anchorId"/> in <paramref name="siblings"/> eingefügt (ohne Anker: ans Ende). Liefert alle Geschwister
    /// mit fortlaufender Position (10, 20, 30 …) – Abstände lassen spätere Einzelverschiebungen ohne Umnummerieren zu.
    /// </summary>
    public static IReadOnlyList<(Guid Id, int SortOrder)> Reorder(IReadOnlyList<Guid> siblings, IReadOnlyList<Guid> moving, Guid? anchorId, bool after)
    {
        ArgumentNullException.ThrowIfNull(siblings);
        ArgumentNullException.ThrowIfNull(moving);
        var movingSet = moving.ToHashSet();
        var rest = siblings.Where(id => !movingSet.Contains(id)).ToList();
        var index = anchorId is { } a && rest.IndexOf(a) is var i and >= 0 ? (after ? i + 1 : i) : rest.Count;
        rest.InsertRange(index, moving.Distinct());
        return rest.Select((id, n) => (id, (n + 1) * 10)).ToList();
    }

    private static bool HasSelectedAncestor(Guid? start, HashSet<Guid> selectedFolders, Dictionary<Guid, Guid?> parents)
    {
        var seen = new HashSet<Guid>();
        for (var id = start; id is { } current; id = parents.GetValueOrDefault(current))
        {
            if (selectedFolders.Contains(current)) return true;
            if (!seen.Add(current)) break;
        }
        return false;
    }
}
