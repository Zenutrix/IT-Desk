namespace ITDesk.Core.Tests;

public class TypeAheadTests
{
    private static readonly string[] Names = ["Intern", "Server", "Kunden", "Beispiel GmbH", "Firewall", "Hotel Seeblick", "Switch Keller"];

    [Fact]
    public void Jumps_to_prefix_match_from_anywhere()
    {
        Assert.Equal(0, TypeAhead.FindNext(Names, current: 2, "inter", advance: false));
    }

    [Fact]
    public void Longer_text_keeps_current_if_it_still_matches()
    {
        Assert.Equal(1, TypeAhead.FindNext(Names, current: 1, "se", advance: false));
        Assert.Equal(6, TypeAhead.FindNext(Names, current: 1, "sw", advance: false));
    }

    [Fact]
    public void Same_letter_repeated_cycles_through_matches()
    {
        Assert.Equal(6, TypeAhead.FindNext(Names, current: 1, "ss", advance: false));
        Assert.Equal(1, TypeAhead.FindNext(Names, current: 6, "sss", advance: false));
    }

    [Fact]
    public void Falls_back_to_word_start_then_contains()
    {
        Assert.Equal(5, TypeAhead.FindNext(Names, current: -1, "seeb", advance: false));
        Assert.Equal(4, TypeAhead.FindNext(Names, current: -1, "wall", advance: false));
        Assert.Equal(-1, TypeAhead.FindNext(Names, current: -1, "xyz", advance: false));
    }

    [Fact]
    public void Buffer_resets_after_pause()
    {
        var t = new DateTime(2026, 1, 1, 12, 0, 0);
        Assert.Equal("ab", TypeAhead.Append("a", "b", t, t.AddMilliseconds(300)));
        Assert.Equal("b", TypeAhead.Append("a", "b", t, t.AddSeconds(2)));
    }

    [Fact]
    public void Collapses_folders_opened_for_an_earlier_hit()
    {
        // Sprungsuche hat „Kunden“ und darin „Gross“ geöffnet; der neue Treffer liegt unter „Kunden\Klein“
        Assert.Equal(["Gross"], TypeAhead.FoldersToCollapse(["Kunden", "Gross"], pathToHit: ["Kunden", "Klein"]));
    }

    [Fact]
    public void Keeps_folders_on_the_path_to_the_new_hit()
    {
        Assert.Empty(TypeAhead.FoldersToCollapse(["Kunden", "Klein"], pathToHit: ["Kunden", "Klein"]));
    }
}
