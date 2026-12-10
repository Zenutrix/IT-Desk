using ITDesk.Core;

namespace ITDesk.Core.Tests;

public class TreeSearchTests
{
    // Ordner im Suchergebnis: Name, Anzahl direkter Kinder (Zeilen beim Aufklappen), Unterordner
    private sealed record F(string Name, int Rows, params F[] Subs);

    private static List<string> Plan(IReadOnlyCollection<F> roots, int budget) =>
        TreeSearch.FoldersToExpand(roots, roots.Count, f => f.Rows, f => f.Subs, budget).Select(f => f.Name).ToList();

    [Fact]
    public void Small_Result_Expands_Everything()
    {
        var roots = new[] { new F("A", 2, new F("A1", 3)), new F("B", 1) };
        Assert.Equal(["A", "B", "A1"], Plan(roots, 300));
    }

    [Fact]
    public void Large_Result_Stays_Within_Row_Budget()
    {
        // 10 Ordner mit je 500 Treffern: aufklappen würde 5000 Zeilen erzeugen
        var roots = Enumerable.Range(0, 10).Select(i => new F($"K{i}", 500)).ToArray();
        Assert.Empty(Plan(roots, 300));
    }

    [Fact]
    public void Expands_Breadth_First_Until_Budget_Is_Used()
    {
        var roots = new[]
        {
            new F("Kunden", 3, new F("Gross", 400), new F("Klein", 5)),
            new F("Intern", 4),
        };
        // 2 + 3 + 4 Zeilen passen, „Gross“ sprengt das Budget, „Klein“ passt noch
        Assert.Equal(["Kunden", "Intern", "Klein"], Plan(roots, 50));
    }

    [Fact]
    public void Unexpanded_Folder_Hides_Its_Subfolders()
    {
        var roots = new[] { new F("Gross", 400, new F("Darin", 1)) };
        Assert.Empty(Plan(roots, 50));
    }
}
