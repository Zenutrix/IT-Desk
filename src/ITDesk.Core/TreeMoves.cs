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
