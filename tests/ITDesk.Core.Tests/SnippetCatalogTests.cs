using ITDesk.Core;
using Xunit;

namespace ITDesk.Core.Tests;

public class SnippetCatalogTests
{
    [Fact]
    public void Catalog_covers_the_main_systems()
    {
        var groups = SnippetCatalog.Groups.Select(g => g.Name).ToList();
        foreach (var expected in new[] { "Linux", "Debian / Ubuntu", "RHEL / Rocky / Alma", "Windows / PowerShell", "Cisco IOS", "Aruba AOS-CX", "Juniper Junos", "MikroTik RouterOS", "FortiGate", "Docker", "Kubernetes", "Netzwerk-Diagnose" })
            Assert.Contains(expected, groups);
        Assert.All(SnippetCatalog.Groups, g => Assert.True(g.Items.Count >= 4, g.Name));
    }

    [Fact]
    public void Names_are_unique_per_group_and_texts_not_empty()
    {
        foreach (var g in SnippetCatalog.Groups)
        {
            Assert.Equal(g.Items.Count, g.Items.Select(i => i.Name).Distinct().Count());
            Assert.All(g.Items, i => Assert.False(string.IsNullOrWhiteSpace(i.Text), $"{g.Name}: {i.Name}"));
        }
    }

    [Theory]
    [InlineData(" reboot")]
    [InlineData("shutdown")]
    [InlineData("Restart-Computer")]
    [InlineData("write memory")]
    [InlineData("reload")]
    [InlineData("rm ")]
    [InlineData("apt upgrade")]
    [InlineData("dnf upgrade")]
    [InlineData("systemctl restart")]
    [InlineData("commit")]
    public void Changing_commands_never_run_on_their_own(string fragment)
    {
        var risky = SnippetCatalog.Groups.SelectMany(g => g.Items).Where(i => i.Text.Contains(fragment, StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.All(risky, i => Assert.False(i.AppendEnter, $"{i.Name} würde sofort ausgeführt"));
    }

    [Fact]
    public void To_snippet_creates_a_new_personal_copy()
    {
        var item = SnippetCatalog.Groups[0].Items[0];
        var a = item.ToSnippet();
        var b = item.ToSnippet();
        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal(item.Text, a.Text);
        Assert.Equal(item.AppendEnter, a.AppendEnter);
    }
}
