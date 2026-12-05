namespace ITDesk.Core;

/// <summary>Kennzahlen für die Übersichtsseite: ganze Datenquelle oder ein Ordner samt Unterordnern.</summary>
public sealed record DashboardStats(
    int Entries,
    int Folders,
    int Favorites,
    IReadOnlyList<DashboardStats.TypeCount> ByType,
    IReadOnlyList<Entry> Recent)
{
    public sealed record TypeCount(ConnectionType Type, int Count);

    /// <param name="folderId">null = ganze Datenquelle; sonst dieser Ordner mit allen Unterordnern.</param>
    public static DashboardStats Compute(IEnumerable<Entry> entries, IEnumerable<Folder> folders, Guid? folderId, int recentCount = 6)
    {
        var folderList = folders.ToList();
        List<Entry> inScope;
        int folderCount;
        if (folderId is { } root)
        {
            var children = folderList.Where(f => f.ParentId is not null).ToLookup(f => f.ParentId!.Value, f => f.Id);
            var scope = new HashSet<Guid>();
            var queue = new Queue<Guid>([root]);
            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                if (!scope.Add(id)) continue; // Schutz gegen fehlerhafte Zyklen
                foreach (var child in children[id]) queue.Enqueue(child);
            }
            folderCount = scope.Count - 1;
            inScope = entries.Where(e => e.FolderId is { } f && scope.Contains(f)).ToList();
        }
        else
        {
            folderCount = folderList.Count;
            inScope = entries.ToList();
        }

        var byType = inScope.GroupBy(e => e.Type)
            .Select(g => new TypeCount(g.Key, g.Count()))
            .OrderByDescending(t => t.Count).ThenBy(t => ConnectionTypeInfo.DisplayName(t.Type), StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var recent = inScope.OrderByDescending(e => e.UpdatedAt).Take(recentCount).ToList();
        return new DashboardStats(inScope.Count, folderCount, inScope.Count(e => e.IsFavorite), byType, recent);
    }
}
