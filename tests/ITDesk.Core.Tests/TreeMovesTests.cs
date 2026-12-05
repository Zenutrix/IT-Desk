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
