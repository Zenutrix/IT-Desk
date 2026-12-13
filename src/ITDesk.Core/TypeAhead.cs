namespace ITDesk.Core;

/// <summary>
/// „Lostippen und springen“ in Listen und Bäumen: findet den nächsten Namen, der mit dem getippten Text beginnt
/// (Groß-/Kleinschreibung egal). Ohne Treffer am Wortanfang zählt auch ein Treffer mitten im Namen.
/// </summary>
public static class TypeAhead
{
    /// <summary>Zeit ohne Tastendruck, nach der eine neue Suche beginnt.</summary>
    public static readonly TimeSpan ResetAfter = TimeSpan.FromMilliseconds(1100);

    /// <param name="names">Namen in Anzeigereihenfolge (Baum: Tiefensuche).</param>
    /// <param name="current">Index der aktuellen Auswahl oder -1.</param>
    /// <param name="text">Bisher getippter Text.</param>
    /// <param name="advance">true = erst nach der aktuellen Auswahl suchen (neue Suche / gleicher Buchstabe wiederholt).</param>
    /// <returns>Index des Treffers oder -1.</returns>
    public static int FindNext(IReadOnlyList<string> names, int current, string text, bool advance)
    {
        if (names.Count == 0 || string.IsNullOrEmpty(text)) return -1;

        // Gleicher Buchstabe mehrfach („sss“) blättert durch alle Treffer mit „s“.
        if (text.Length > 1 && text.All(c => char.ToUpperInvariant(c) == char.ToUpperInvariant(text[0])))
        {
            text = text[..1];
            advance = true;
        }

        var start = current < 0 ? 0 : (advance ? current + 1 : current);
        var hit = Scan(names, start, n => n.StartsWith(text, StringComparison.CurrentCultureIgnoreCase));
        if (hit < 0) hit = Scan(names, start, n => StartsWord(n, text));
        if (hit < 0) hit = Scan(names, start, n => n.Contains(text, StringComparison.CurrentCultureIgnoreCase));
        return hit;
    }

    /// <summary>Neue Suche beginnen oder fortsetzen? Liefert den neuen Suchtext.</summary>
    public static string Append(string buffer, string input, DateTime lastInput, DateTime now) =>
        now - lastInput > ResetAfter ? input : buffer + input;

    /// <summary>Zeit nach dem letzten Tastendruck, bis zum Treffer gesprungen wird (Aufklappen und Scrollen kosten im großen Baum).</summary>
    public static readonly TimeSpan RevealDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Ordner, die die Sprungsuche für frühere Treffer aufgeklappt hat und die nicht auf dem Pfad zum neuen Treffer liegen.
    /// Sie werden wieder zugeklappt, sonst wächst der sichtbare Baum mit jedem Sprung.
    /// </summary>
    public static List<T> FoldersToCollapse<T>(IEnumerable<T> openedByTypeAhead, IEnumerable<T> pathToHit)
    {
        var keep = new HashSet<T>(pathToHit);
        return openedByTypeAhead.Where(f => !keep.Contains(f)).ToList();
    }

    private static int Scan(IReadOnlyList<string> names, int start, Func<string, bool> match)
    {
        for (var i = 0; i < names.Count; i++)
        {
            var idx = (start + i) % names.Count;
            if (match(names[idx])) return idx;
        }
        return -1;
    }

    // Treffer am Anfang eines Wortes, z. B. „lake“ findet „Hotel Lakeside“.
    private static bool StartsWord(string name, string text)
    {
        for (var i = name.IndexOf(text, StringComparison.CurrentCultureIgnoreCase); i >= 0;
             i = name.IndexOf(text, i + 1, StringComparison.CurrentCultureIgnoreCase))
        {
            if (i == 0 || !char.IsLetterOrDigit(name[i - 1])) return true;
        }
        return false;
    }
}
