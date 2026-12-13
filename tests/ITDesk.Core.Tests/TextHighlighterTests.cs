namespace ITDesk.Core.Tests;

public class TextHighlighterTests
{
    [Fact]
    public void Word_rules_match_whole_words_only_and_respect_case_option()
    {
        var h = new TextHighlighter([new HighlightRule { Pattern = "up", Foreground = "#00FF00" }]);
        var spans = h.Match("Gi1/0/1 is UP, setup done");
        var s = Assert.Single(spans);
        Assert.Equal(11, s.Start);
        Assert.Equal(2, s.Length);
        Assert.Equal(0x00FF00u, s.Foreground);

        var strict = new TextHighlighter([new HighlightRule { Pattern = "up", IgnoreCase = false }]);
        Assert.Empty(strict.Match("is UP"));
    }

    [Fact]
    public void Earlier_rules_win_on_overlap()
    {
        var h = new TextHighlighter(
        [
            new HighlightRule { Pattern = "err-disabled", Foreground = "#FF0000" },
            new HighlightRule { Pattern = "disabled", Foreground = "#888888" },
        ]);
        var spans = h.Match("Gi1/0/2 err-disabled; Gi1/0/3 disabled");
        Assert.Equal(2, spans.Length);
        Assert.Equal((8, 12, 0xFF0000u), (spans[0].Start, spans[0].Length, spans[0].Foreground!.Value));
        Assert.Equal(0x888888u, spans[1].Foreground);
    }

    [Fact]
    public void Invalid_or_empty_matching_regex_is_reported_and_ignored()
    {
        Assert.False(TextHighlighter.TryCompile(new HighlightRule { Pattern = "(", IsRegex = true }, out _, out var e1));
        Assert.NotNull(e1);
        Assert.False(TextHighlighter.TryCompile(new HighlightRule { Pattern = "a*", IsRegex = true }, out _, out var e2));
        Assert.Contains("leer", e2);
        Assert.True(new TextHighlighter([new HighlightRule { Pattern = "(", IsRegex = true }]).IsEmpty);
    }

    [Fact]
    public void Network_template_marks_status_ips_and_interfaces()
    {
        var rules = TextHighlighter.Templates.First(t => t.Name.StartsWith("Netzwerk")).Rules;
        var h = new TextHighlighter(rules);
        const string line = "GigabitEthernet1/0/1 is up, line protocol is down  10.0.0.1/24";
        var spans = h.Match(line);
        Assert.Contains(spans, s => line.Substring(s.Start, s.Length) == "GigabitEthernet1/0/1");
        Assert.Contains(spans, s => line.Substring(s.Start, s.Length) == "up" && s.Bold);
        Assert.Contains(spans, s => line.Substring(s.Start, s.Length) == "down");
        Assert.Contains(spans, s => line.Substring(s.Start, s.Length) == "10.0.0.1/24");
    }
}

public class HighlightTemplateTests
{
    [Fact]
    public void All_template_rules_compile()
    {
        foreach (var (name, rules) in TextHighlighter.Templates)
            foreach (var r in rules)
                Assert.True(TextHighlighter.TryCompile(r, out _, out var err), $"{name}: {r.Pattern}: {err}");
    }

    private static string[] Marked(string template, string line)
    {
        var rules = TextHighlighter.Templates.First(t => t.Name == template).Rules;
        return [.. new TextHighlighter(rules).Match(line).Select(s => line.Substring(s.Start, s.Length))];
    }

    [Theory]
    [InlineData("Cisco IOS / NX-OS", "%LINEPROTO-5-UPDOWN: Line protocol on Interface GigabitEthernet0/1, changed state to down", "%LINEPROTO-5-UPDOWN", "down")]
    [InlineData("Cisco IOS / NX-OS", "Router(config-if)# no shutdown", "Router(config-if)#", "no shutdown")]
    [InlineData("Aruba AOS-CX / AOS-S", "1/1/12  up  1000  auto  --  vlan 20", "1/1/12", "up")]
    [InlineData("Juniper Junos", "ge-0/0/1  up  down  inet 10.1.1.1/30", "ge-0/0/1", "down")]
    [InlineData("MikroTik RouterOS", "[admin@MikroTik] /interface> print  ether1 disabled", "[admin@MikroTik] /interface>", "disabled")]
    [InlineData("FortiGate", "action=deny policyid=12 srcip=192.168.1.5", "action=deny", "192.168.1.5")]
    [InlineData("Debian / Ubuntu", "E: Unable to locate package nginxx", "E:", "Unable to locate package")]
    [InlineData("Debian / Ubuntu", "nginx.service - A high performance web server  Active: active (running)", "nginx.service", "active (running)")]
    [InlineData("RHEL / Rocky / Alma", "SELinux is preventing /usr/sbin/httpd from name_bind access", "SELinux is preventing", "/usr/sbin/httpd")]
    [InlineData("Docker / Kubernetes", "web-7d4b9c-x2 0/1 CrashLoopBackOff 5 3m", "CrashLoopBackOff", "0/1")]
    public void Vendor_templates_mark_typical_output(string template, string line, string first, string second)
    {
        var marked = Marked(template, line);
        Assert.Contains(first, marked);
        Assert.Contains(second, marked);
    }

    [Fact]
    public void Template_names_are_unique()
    {
        var names = TextHighlighter.Templates.Select(t => t.Name).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
    }

    [Fact]
    public void Whole_word_rule_respects_word_boundaries()
    {
        var rule = new HighlightRule
        {
            Pattern = @"(?<![\w-])" + System.Text.RegularExpressions.Regex.Escape("sw-core01") + @"(?![\w-])",
            IsRegex = true, Foreground = "#F5CD6B",
        };
        var h = new TextHighlighter([rule]);
        Assert.NotEmpty(h.Match("ping sw-core01 ok"));
        Assert.Empty(h.Match("ping sw-core011 ok"));
    }
}
