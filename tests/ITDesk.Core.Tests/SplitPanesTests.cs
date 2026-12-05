using ITDesk.Core;
using Xunit;

namespace ITDesk.Core.Tests;

public class SplitPanesTests
{
    private sealed class Tab(string name) { public override string ToString() => name; }

    private static readonly Tab Overview = new("Übersicht"), A = new("A"), B = new("B"), C = new("C");

    [Fact]
    public void Without_Split_Left_Follows_Selection()
    {
        var (left, right) = SplitPanes.Resolve([Overview, A], A, Overview, null);
        Assert.Same(A, left);
        Assert.Null(right);
    }

    [Fact]
    public void SplitRight_Of_Left_Tab_Moves_Left_To_Neighbour()
    {
        var (left, right) = SplitPanes.SplitRight([Overview, A, B], B, B);
        Assert.Same(B, right);
        Assert.Same(A, left);
        (left, right) = SplitPanes.SplitRight([Overview, A, B], Overview, Overview);
        Assert.Same(Overview, right);
        Assert.Same(A, left);
    }

    [Fact]
    public void SplitRight_Of_Other_Tab_Keeps_Left()
    {
        var (left, right) = SplitPanes.SplitRight([Overview, A, B], A, C);
        Assert.Null(right); // C gehört nicht zu den Tabs
        (left, right) = SplitPanes.SplitRight([Overview, A, B], A, B);
        Assert.Same(A, left);
        Assert.Same(B, right);
    }

    [Fact]
    public void SplitRight_Needs_Two_Tabs()
    {
        var (left, right) = SplitPanes.SplitRight([Overview], Overview, Overview);
        Assert.Same(Overview, left);
        Assert.Null(right);
    }

    [Fact]
    public void Selecting_Right_Tab_Does_Not_Show_It_Twice()
    {
        var (left, right) = SplitPanes.Resolve([Overview, A, B], B, A, B);
        Assert.Same(A, left);
        Assert.Same(B, right);
    }

    [Fact]
    public void Selecting_Other_Tab_Changes_Only_Left()
    {
        var (left, right) = SplitPanes.Resolve([Overview, A, B], Overview, A, B);
        Assert.Same(Overview, left);
        Assert.Same(B, right);
    }

    [Fact]
    public void Closing_Right_Tab_Ends_Split()
    {
        var (left, right) = SplitPanes.Resolve([Overview, A], A, A, B);
        Assert.Same(A, left);
        Assert.Null(right);
    }

    [Fact]
    public void Closing_Left_Tab_Picks_Another_Left()
    {
        // A war links und wurde geschlossen; die Auswahl ist auf den rechten Tab B gesprungen.
        var (left, right) = SplitPanes.Resolve([Overview, B], B, A, B);
        Assert.Same(Overview, left);
        Assert.Same(B, right);
    }

    [Fact]
    public void Only_Right_Tab_Left_Ends_Split()
    {
        var (left, right) = SplitPanes.Resolve([B], B, A, B);
        Assert.Same(B, left);
        Assert.Null(right);
    }
}
