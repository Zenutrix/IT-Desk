using ITDesk.Core;
using Xunit;

namespace ITDesk.Core.Tests;

public class DashboardStatsTests
{
    private static readonly Folder Kunden = new() { Name = "Kunden" };
    private static readonly Folder Mueller = new() { Name = "Müller", ParentId = Kunden.Id };
    private static readonly Folder Intern = new() { Name = "Intern" };

    private static Entry E(string name, ConnectionType t, Guid? folder, bool fav = false, int daysAgo = 0) => new()
    {
        Name = name, Type = t, FolderId = folder, IsFavorite = fav, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-daysAgo),
    };

    private static readonly Entry[] All =
    [
        E("dc01", ConnectionType.Rdp, Mueller.Id, fav: true, daysAgo: 1),
        E("web", ConnectionType.Ssh, Mueller.Id, daysAgo: 5),
        E("fw", ConnectionType.WinBox, Kunden.Id, daysAgo: 0),
        E("wiki", ConnectionType.Web, Intern.Id, fav: true, daysAgo: 3),
        E("root-ssh", ConnectionType.Ssh, null, daysAgo: 9),
    ];

    [Fact]
    public void Whole_source_counts_everything()
    {
        var s = DashboardStats.Compute(All, [Kunden, Mueller, Intern], null);
        Assert.Equal(5, s.Entries);
        Assert.Equal(3, s.Folders);
        Assert.Equal(2, s.Favorites);
    }

    [Fact]
    public void Folder_scope_includes_subfolders_only()
    {
        var s = DashboardStats.Compute(All, [Kunden, Mueller, Intern], Kunden.Id);
        Assert.Equal(3, s.Entries);
        Assert.Equal(1, s.Folders); // nur Unterordner, nicht der Ordner selbst
        Assert.Equal(1, s.Favorites);
    }

    [Fact]
    public void Types_are_sorted_by_count_then_name()
    {
        var s = DashboardStats.Compute(All, [Kunden, Mueller, Intern], null);
        Assert.Equal(ConnectionType.Ssh, s.ByType[0].Type);
        Assert.Equal(2, s.ByType[0].Count);
        Assert.Equal(4, s.ByType.Count);
    }

    [Fact]
    public void Recent_is_newest_first_and_limited()
    {
        var s = DashboardStats.Compute(All, [Kunden, Mueller, Intern], null, recentCount: 3);
        Assert.Equal(["fw", "dc01", "wiki"], s.Recent.Select(e => e.Name));
    }
}
