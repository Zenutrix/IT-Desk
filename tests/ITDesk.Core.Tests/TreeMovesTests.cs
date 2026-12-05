using ITDesk.Core;
using Xunit;

namespace ITDesk.Core.Tests;

public class TreeMovesTests
{
    // Baum: A ─ B ─ C, daneben D
    private static readonly Folder A = new() { Name = "A" };
    private static readonly Folder B = new() { Name = "B", ParentId = A.Id };
    private static readonly Folder C = new() { Name = "C", ParentId = B.Id };
    private static readonly Folder D = new() { Name = "D" };
    private static readonly Folder[] All = [A, B, C, D];

    [Fact]
    public void Folder_Cannot_Move_Into_Itself_Or_Descendant()
    {
        Assert.False(TreeMoves.CanMoveFolder(All, A.Id, A.Id));
        Assert.False(TreeMoves.CanMoveFolder(All, A.Id, B.Id));
        Assert.False(TreeMoves.CanMoveFolder(All, A.Id, C.Id));
    }

    [Fact]
    public void Folder_Can_Move_To_Sibling_Ancestor_Or_Root()
    {
        Assert.True(TreeMoves.CanMoveFolder(All, A.Id, D.Id));
        Assert.True(TreeMoves.CanMoveFolder(All, C.Id, A.Id));
        Assert.True(TreeMoves.CanMoveFolder(All, C.Id, null));
    }

    [Fact]
    public void CanMoveFolder_Terminates_On_Cycle()
    {
        var x = new Folder { Name = "X" };
        var y = new Folder { Name = "Y", ParentId = x.Id };
        x.ParentId = y.Id;
        var z = new Folder { Name = "Z" };
        Assert.True(TreeMoves.CanMoveFolder([x, y, z], z.Id, x.Id));
    }

    [Fact]
    public void TopLevelSelection_Drops_Items_Inside_Selected_Folders()
    {
        var entryInC = new TreeItemRef(Guid.NewGuid(), false, C.Id);
        var entryInD = new TreeItemRef(Guid.NewGuid(), false, D.Id);
        var rootEntry = new TreeItemRef(Guid.NewGuid(), false, null);
        var selected = new[] { new TreeItemRef(B.Id, true, A.Id), new TreeItemRef(C.Id, true, B.Id), entryInC, entryInD, rootEntry };

        var result = TreeMoves.TopLevelSelection(selected, All);

        Assert.Equal([B.Id, entryInD.Id, rootEntry.Id], result);
    }

    [Fact]
    public void TopLevelSelection_Keeps_Order_And_Removes_Duplicates()
    {
        var e = new TreeItemRef(Guid.NewGuid(), false, D.Id);
        var result = TreeMoves.TopLevelSelection([e, new TreeItemRef(A.Id, true, null), e], All);
        Assert.Equal([e.Id, A.Id], result);
    }
}

public class TreeOrderTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(), C = Guid.NewGuid(), D = Guid.NewGuid();

    [Fact]
    public void Insert_Before_And_After_Anchor()
    {
        Assert.Equal([B, C, A, D], TreeMoves.Reorder([A, B, C, D], [A], C, after: true).Select(x => x.Id));
        Assert.Equal([D, A, B, C], TreeMoves.Reorder([A, B, C, D], [D], A, after: false).Select(x => x.Id));
    }

    [Fact]
    public void Several_Items_Keep_Their_Order_And_Get_Spaced_Numbers()
    {
        var r = TreeMoves.Reorder([A, B, C, D], [C, A], D, after: true);
        Assert.Equal([B, D, C, A], r.Select(x => x.Id));
        Assert.Equal([10, 20, 30, 40], r.Select(x => x.SortOrder));
    }

    [Fact]
    public void New_Item_From_Other_Folder_And_No_Anchor_Goes_Last()
    {
        Assert.Equal([A, B, D], TreeMoves.Reorder([A, B], [D], null, after: false).Select(x => x.Id));
        Assert.Equal([A, D, B], TreeMoves.Reorder([A, B], [D], B, after: false).Select(x => x.Id));
    }

    [Fact]
    public void Ordered_Puts_Positioned_First_Then_Alphabetical()
    {
        var items = new[]
        {
            new Folder { Name = "Zeta" }, new Folder { Name = "alpha" },
            new Folder { Name = "Mitte", SortOrder = 20 }, new Folder { Name = "Erster", SortOrder = 10 },
        };
        Assert.Equal(["Erster", "Mitte", "alpha", "Zeta"], TreeMoves.Ordered(items, StringComparer.OrdinalIgnoreCase).Select(f => f.Name));
    }
}
