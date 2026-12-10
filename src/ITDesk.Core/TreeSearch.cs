namespace ITDesk.Core;

/// <summary>Regeln für das Suchergebnis im Navigationsbaum.</summary>
public static class TreeSearch
{
    /// <summary>
    /// Höchstens so viele Zeilen werden im Suchergebnis durch automatisches Aufklappen sichtbar.
    /// Der Baum erzeugt für jede sichtbare Zeile ein Steuerelement; Tausende davon lassen die Oberfläche hängen.
    /// </summary>
    public const int VisibleRowBudget = 300;

    /// <summary>
    /// Welche Ordner im Suchergebnis aufgeklappt werden: Ebene für Ebene von oben, solange die sichtbaren Zeilen
    /// ins Budget passen. Ein Ordner, der nicht passt, bleibt zu (seine Trefferzahl steht daneben), seine Unterordner damit auch.
    /// </summary>
    /// <param name="topLevelFolders">Ordner auf der obersten Ebene des Ergebnisses.</param>
    /// <param name="topLevelRows">Zeilen, die ohnehin sichtbar sind (alle Knoten der obersten Ebene).</param>
    /// <param name="childRows">Zeilen, die das Aufklappen eines Ordners hinzufügt (seine direkten Kinder).</param>
    /// <param name="subFolders">Unterordner eines Ordners im Ergebnis.</param>
    public static List<T> FoldersToExpand<T>(IEnumerable<T> topLevelFolders, int topLevelRows,
        Func<T, int> childRows, Func<T, IEnumerable<T>> subFolders, int budget = VisibleRowBudget)
    {
        var expand = new List<T>();
        var visible = topLevelRows;
        var queue = new Queue<T>(topLevelFolders);
        while (queue.TryDequeue(out var folder))
        {
            var rows = childRows(folder);
            if (rows == 0 || visible + rows > budget) continue;
            visible += rows;
            expand.Add(folder);
            foreach (var sub in subFolders(folder)) queue.Enqueue(sub);
        }
        return expand;
    }
}
