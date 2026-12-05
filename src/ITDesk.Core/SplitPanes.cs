namespace ITDesk.Core;

/// <summary>
/// Geteilte Ansicht: Links zeigt der gewählte Tab, rechts ein fest angehefteter Tab.
/// Ein Tab erscheint nie auf beiden Seiten; fehlt ein zweiter Tab, endet die Teilung.
/// </summary>
public static class SplitPanes
{
    /// <summary>Linke und rechte Seite nach einem Auswahlwechsel oder dem Schließen eines Tabs.</summary>
    public static (T? Left, T? Right) Resolve<T>(IReadOnlyList<T> tabs, T? selected, T? left, T? right) where T : class
    {
        if (right is not null && !tabs.Contains(right)) right = null;
        if (right is null) return (selected is not null && tabs.Contains(selected) ? selected : tabs.FirstOrDefault(), null);

        // Der rechte Tab in der Leiste gewählt: links bleibt, was dort war.
        if (selected is not null && !ReferenceEquals(selected, right) && tabs.Contains(selected)) left = selected;
        if (left is null || ReferenceEquals(left, right) || !tabs.Contains(left)) left = Neighbour(tabs, right);
        return left is null ? (right, null) : (left, right);
    }

    /// <summary>
    /// <paramref name="tab"/> rechts anheften. War er links zu sehen, rückt links der Nachbar-Tab nach.
    /// Mit weniger als zwei Tabs bleibt die Ansicht ungeteilt.
    /// </summary>
    public static (T? Left, T? Right) SplitRight<T>(IReadOnlyList<T> tabs, T? left, T tab) where T : class
    {
        if (tabs.Count < 2 || !tabs.Contains(tab)) return (left, null);
        var newLeft = left is not null && !ReferenceEquals(left, tab) && tabs.Contains(left) ? left : Neighbour(tabs, tab);
        return newLeft is null ? (left, null) : (newLeft, tab);
    }

    /// <summary>Tab vor <paramref name="tab"/>, sonst der danach.</summary>
    private static T? Neighbour<T>(IReadOnlyList<T> tabs, T tab) where T : class
    {
        var index = -1;
        for (var i = 0; i < tabs.Count; i++)
            if (ReferenceEquals(tabs[i], tab)) { index = i; break; }
        if (index > 0) return tabs[index - 1];
        return tabs.Count > index + 1 && index + 1 >= 0 && !ReferenceEquals(tabs[index + 1], tab) ? tabs[index + 1] : null;
    }
}
