using System.Globalization;
using System.Text.RegularExpressions;

namespace ITDesk.Core;

/// <summary>Hervorgehobener Bereich einer Zeile (Spalten), Farben als 0xRRGGBB.</summary>
public readonly record struct HighlightSpan(int Start, int Length, uint? Foreground, uint? Background, bool Bold, bool Underline);

/// <summary>
/// Wendet Hervorhebungsregeln auf Terminalzeilen an. Frühere Regeln haben Vorrang (ein Zeichen wird nur einmal eingefärbt).
/// Reguläre Ausdrücke laufen mit Zeitlimit, damit eine schlechte Regel das Terminal nicht blockiert.
/// </summary>
public sealed class TextHighlighter
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(30);

    private readonly List<(Regex Regex, uint? Fg, uint? Bg, bool Bold, bool Underline)> _rules = [];
    private readonly Dictionary<string, HighlightSpan[]> _cache = new(StringComparer.Ordinal);

    public TextHighlighter(IEnumerable<HighlightRule> rules)
    {
        foreach (var r in rules)
        {
            if (!r.Enabled || string.IsNullOrWhiteSpace(r.Pattern)) continue;
            if (TryCompile(r, out var regex, out _))
                _rules.Add((regex!, ParseColor(r.Foreground), ParseColor(r.Background), r.Bold, r.Underline));
        }
    }

    public bool IsEmpty => _rules.Count == 0;

    /// <summary>Prüft eine Regel; liefert eine verständliche Fehlermeldung bei ungültigem Ausdruck.</summary>
    public static bool TryCompile(HighlightRule rule, out Regex? regex, out string? error)
    {
        regex = null;
        error = null;
        var options = RegexOptions.CultureInvariant | (rule.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        // Ganzes Wort: an Wortgrenzen, aber auch für Wörter mit Sonderzeichen (z. B. „err-disabled“) passend.
        var pattern = rule.IsRegex ? rule.Pattern : $@"(?<![\w-]){Regex.Escape(rule.Pattern.Trim())}(?![\w-])";
        try
        {
            regex = new Regex(pattern, options, MatchTimeout);
            if (regex.IsMatch("")) { error = "Der Ausdruck passt auf leeren Text."; regex = null; return false; }
            return true;
        }
        catch (ArgumentException ex)
        {
            error = $"Ungültiger regulärer Ausdruck: {ex.Message}";
            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            error = "Der Ausdruck ist zu aufwendig.";
            return false;
        }
    }

    /// <summary>Hervorhebungen einer Zeile (Ergebnis wird zwischengespeichert).</summary>
    public HighlightSpan[] Match(string line)
    {
        if (_rules.Count == 0 || line.Length == 0) return [];
        if (_cache.TryGetValue(line, out var cached)) return cached;

        var taken = new bool[line.Length];
        var spans = new List<HighlightSpan>();
        foreach (var (regex, fg, bg, bold, underline) in _rules)
        {
            try
            {
                for (var m = regex.Match(line); m.Success; m = m.NextMatch())
                {
                    if (m.Length == 0) continue;
                    // Bereiche, die eine frühere Regel schon belegt, werden ausgespart.
                    var start = -1;
                    for (var i = m.Index; i <= m.Index + m.Length; i++)
                    {
                        var free = i < m.Index + m.Length && !taken[i];
                        if (free && start < 0) start = i;
                        else if (!free && start >= 0)
                        {
                            spans.Add(new HighlightSpan(start, i - start, fg, bg, bold, underline));
                            for (var k = start; k < i; k++) taken[k] = true;
                            start = -1;
                        }
                    }
                }
            }
            catch (RegexMatchTimeoutException) { /* Regel überspringen */ }
        }

        var result = spans.OrderBy(s => s.Start).ToArray();
        if (_cache.Count > 4000) _cache.Clear();
        _cache[line] = result;
        return result;
    }

    public static uint? ParseColor(string? hex) =>
        hex is { Length: 7 } && hex[0] == '#' && uint.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>Fertige Regelsets als Ausgangspunkt.</summary>
    public static IReadOnlyList<(string Name, List<HighlightRule> Rules)> Templates { get; } =
    [
        ("Netzwerk (Switches/Router)",
        [
            new() { Pattern = "err-disabled", Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(down|notconnect|notconnected|disabled|inactive|shutdown|blocked|err)\b", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(up|connected|forwarding|active|enabled|established|full)\b", IsRegex = true, Foreground = "#7EE2A8", Bold = true },
            new() { Pattern = @"\b(error|errors|failed|failure|denied|invalid|crc|collisions?)\b", IsRegex = true, Foreground = "#FF7B72" },
            new() { Pattern = @"\b(warning|warn|half-duplex|flapping)\b", IsRegex = true, Foreground = "#F5CD6B" },
            new() { Pattern = @"\b(?:Gi|Te|Fa|Eth|Ethernet|GigabitEthernet|TenGigabitEthernet|FastEthernet|Po|Port-channel|Vlan|ge-|xe-|et-)[\d/.:-]+\d\b", IsRegex = true, Foreground = "#79BBFF" },
            new() { Pattern = @"\b(?:\d{1,3}\.){3}\d{1,3}(?:/\d{1,2})?\b", IsRegex = true, Foreground = "#6FE0E8" },
            new() { Pattern = @"\b(?:[0-9a-fA-F]{2}[:-]){5}[0-9a-fA-F]{2}\b|\b(?:[0-9a-fA-F]{4}\.){2}[0-9a-fA-F]{4}\b", IsRegex = true, Foreground = "#CDA7FF" },
        ]),
        ("Linux / Logs",
        [
            new() { Pattern = @"\b(error|err|fail(ed|ure)?|fatal|critical|crit|panic|denied|refused)\b", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(warn(ing)?|deprecated|timeout)\b", IsRegex = true, Foreground = "#F5CD6B" },
            new() { Pattern = @"\b(ok|success(ful)?|active \(running\)|started|done)\b", IsRegex = true, Foreground = "#7EE2A8" },
            new() { Pattern = @"\b(?:\d{1,3}\.){3}\d{1,3}(?::\d+)?\b", IsRegex = true, Foreground = "#6FE0E8" },
            new() { Pattern = @"\b\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}", IsRegex = true, Foreground = "#8BA3BF" },
        ]),
        ("Firewall",
        [
            new() { Pattern = @"\b(deny|denied|drop(ped)?|block(ed)?|reject(ed)?|reset)\b", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(accept(ed)?|allow(ed)?|permit(ted)?|pass)\b", IsRegex = true, Foreground = "#7EE2A8", Bold = true },
            new() { Pattern = @"\b(vpn|ipsec|ike|tunnel|phase[12])\b", IsRegex = true, Foreground = "#CDA7FF" },
            new() { Pattern = @"\b(?:\d{1,3}\.){3}\d{1,3}(?:[:/]\d+)?\b", IsRegex = true, Foreground = "#6FE0E8" },
            new() { Pattern = @"\b(tcp|udp|icmp|esp)\b", IsRegex = true, Foreground = "#79BBFF" },
        ]),
        ("Windows / PowerShell",
        [
            new() { Pattern = @"\b(error|failed|exception|denied|stopped)\b", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(warning|pending|degraded)\b", IsRegex = true, Foreground = "#F5CD6B" },
            new() { Pattern = @"\b(running|ok|success|true|healthy)\b", IsRegex = true, Foreground = "#7EE2A8" },
            new() { Pattern = @"\b[A-Za-z]:\\[^\s""]*", IsRegex = true, Foreground = "#79BBFF" },
            new() { Pattern = @"\b(?:\d{1,3}\.){3}\d{1,3}\b", IsRegex = true, Foreground = "#6FE0E8" },
        ]),
        ("Cisco IOS / NX-OS",
        [
            new() { Pattern = @"^[\w.-]+(?:\([\w-]+\))?[#>]", IsRegex = true, Foreground = "#79BBFF", Bold = true },
            new() { Pattern = @"%[A-Z0-9_]+-[0-3]-[A-Z0-9_]+", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"%[A-Z0-9_]+-4-[A-Z0-9_]+", IsRegex = true, Foreground = "#F5CD6B", Bold = true },
            new() { Pattern = @"%[A-Z0-9_]+-[5-7]-[A-Z0-9_]+", IsRegex = true, Foreground = "#CDA7FF", Bold = true },
            new() { Pattern = @"% ?(Invalid input detected|Incomplete command|Ambiguous command|Unknown command)[^\r\n]*", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\bno shutdown\b", IsRegex = true, Foreground = "#7EE2A8", Bold = true },
            new() { Pattern = @"\b(administratively down|err-disabled|down|notconnect|shutdown|disabled|blocking|BLK|suspended|inactive)\b", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(up|connected|forwarding|FWD|active|established|full|FULL)\b", IsRegex = true, Foreground = "#7EE2A8", Bold = true },
            new() { Pattern = @"\b(deny)\b", IsRegex = true, Foreground = "#FF7B72" },
            new() { Pattern = @"\b(permit)\b", IsRegex = true, Foreground = "#7EE2A8" },
            new() { Pattern = @"\b(input errors|CRC|runts|giants|collisions|output drops|flapping|half-duplex)\b", IsRegex = true, Foreground = "#F5CD6B" },
            new() { Pattern = @"\b(?:Gi|Te|Tw|Fo|Hu|Fa|Eth|Ethernet|GigabitEthernet|TenGigabitEthernet|TwentyFiveGigE|FortyGigabitEthernet|HundredGigE|FastEthernet|Po|Port-channel|mgmt|Lo|Loopback|Tu|Tunnel|Vlan|Se|Serial)\d+(?:/\d+)*(?:\.\d+)?\b", IsRegex = true, Foreground = "#79BBFF" },
            .. Addresses(),
        ]),
        ("Aruba AOS-CX / AOS-S",
        [
            new() { Pattern = @"^[\w.-]+(?:\([\w-]+\))?[#>]", IsRegex = true, Foreground = "#79BBFF", Bold = true },
            new() { Pattern = @"\b(down|disabled|blocking|err-disabled|admin-down|not ?connected)\b", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(up|enabled|forwarding|established)\b", IsRegex = true, Foreground = "#7EE2A8", Bold = true },
            new() { Pattern = @"\b(Invalid input|Unknown command|Incomplete input)\b[^\r\n]*", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b\d+/\d+/\d+\b|\b(?:lag|vlan|loopback)\s?\d+\b", IsRegex = true, Foreground = "#79BBFF" },
            new() { Pattern = @"\b(?:\d+/)?[A-Z]\d{1,2}\b", IsRegex = true, IgnoreCase = false, Foreground = "#79BBFF" },
            new() { Pattern = @"\b(warning|warn|half|flapping)\b", IsRegex = true, Foreground = "#F5CD6B" },
            .. Addresses(),
        ]),
        ("Juniper Junos",
        [
            new() { Pattern = @"^[\w.-]+@[\w.-]+[#>%]", IsRegex = true, Foreground = "#79BBFF", Bold = true },
            new() { Pattern = @"\b(commit complete|configuration check succeeds)\b", IsRegex = true, Foreground = "#7EE2A8", Bold = true },
            new() { Pattern = @"\b(syntax error|unknown command|error|commit failed|missing mandatory statement)\b[^\r\n]*", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(down|disabled)\b", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(Idle|Active|Connect|OpenSent|OpenConfirm)\b", IsRegex = true, IgnoreCase = false, Foreground = "#F5CD6B", Bold = true },
            new() { Pattern = @"\b(up|enabled|Established|Full)\b", IsRegex = true, Foreground = "#7EE2A8", Bold = true },
            new() { Pattern = @"\b(?:ge|xe|et|mge|fe)-\d+/\d+/\d+(?:\.\d+)?\b|\b(?:ae|irb|lo|em|fxp|me|vlan|reth)\d*(?:\.\d+)?\b", IsRegex = true, Foreground = "#79BBFF" },
            new() { Pattern = @"^\s*\[edit[^\]]*\]", IsRegex = true, Foreground = "#CDA7FF" },
            .. Addresses(),
        ]),
        ("MikroTik RouterOS",
        [
            new() { Pattern = @"\[[^\]\s]+@[^\]\s]+\][^>\r\n]*>", IsRegex = true, Foreground = "#79BBFF", Bold = true },
            new() { Pattern = @"\b(disabled|invalid|failure|failed|error|down|unreachable)\b", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(running|enabled|bound|established|connected|link-ok)\b", IsRegex = true, Foreground = "#7EE2A8", Bold = true },
            new() { Pattern = @"\b(?:ether|sfp-sfpplus|sfpplus|sfp|qsfpplus|wlan|wifi|bridge|vlan|pppoe-out|l2tp-out|ovpn-out|wireguard|wg|lte|bond)[\w-]*\d*\b", IsRegex = true, Foreground = "#79BBFF" },
            new() { Pattern = @"\b(warning|timeout)\b", IsRegex = true, Foreground = "#F5CD6B" },
            .. Addresses(),
        ]),
        ("FortiGate",
        [
            new() { Pattern = @"\baction=""?(deny|blocked|dropped|close-deny|ip-conn|server-rst|client-rst)""?", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\baction=""?(accept|allow|pass|close|timeout|passthrough)""?", IsRegex = true, Foreground = "#7EE2A8", Bold = true },
            new() { Pattern = @"\blevel=""?(emergency|alert|critical|error)""?", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\blevel=""?warning""?", IsRegex = true, Foreground = "#F5CD6B" },
            new() { Pattern = @"^[\w.-]+(?: \([\w-]+\))? ?[#$]", IsRegex = true, Foreground = "#79BBFF", Bold = true },
            new() { Pattern = @"\b(Command fail|Unknown action|entry not found)\b[^\r\n]*", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(?:srcip|dstip|srcport|dstport|policyid|service|srcintf|dstintf|user|proto|sentbyte|rcvdbyte)=", IsRegex = true, Foreground = "#8BA3BF" },
            new() { Pattern = @"\b(vpn|ipsec|ike|tunnel|phase[12]|sslvpn)\b", IsRegex = true, Foreground = "#CDA7FF" },
            .. Addresses(),
        ]),
        ("Debian / Ubuntu",
        [
            new() { Pattern = @"^(?:E|Err):", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"^W:", IsRegex = true, Foreground = "#F5CD6B", Bold = true },
            new() { Pattern = @"^(?:Get|Hit|Ign):\d*", IsRegex = true, Foreground = "#8BA3BF" },
            new() { Pattern = @"\b(Unable to locate package|Could not resolve|Failed to fetch|dpkg was interrupted|broken packages|unmet dependencies|Permission denied|Could not get lock)\b", IsRegex = true, Foreground = "#FF7B72" },
            new() { Pattern = @"\bactive \((?:running|exited)\)", IsRegex = true, Foreground = "#7EE2A8", Bold = true },
            new() { Pattern = @"\b(?:inactive \(dead\)|failed \([^)]*\)|activating \([^)]*\))", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b[\w@.:-]+\.(?:service|socket|timer|mount|target|path)\b", IsRegex = true, Foreground = "#79BBFF" },
            new() { Pattern = @"\b(Setting up|Unpacking|Preparing to unpack|Processing triggers for|Removing|Purging)\b", IsRegex = true, Foreground = "#6FE0E8" },
            new() { Pattern = @"\b(error|fail(ed|ure)?|fatal|critical|panic|denied|refused|segfault|Out of memory)\b", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(warn(ing)?|deprecated|timeout|degraded)\b", IsRegex = true, Foreground = "#F5CD6B" },
            new() { Pattern = @"\b(ok|success(ful)?|started|done|enabled)\b", IsRegex = true, Foreground = "#7EE2A8" },
            new() { Pattern = @"^(?:[A-Z][a-z]{2} [ \d]\d \d{2}:\d{2}:\d{2}|\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2})", IsRegex = true, Foreground = "#8BA3BF" },
            .. Addresses(),
        ]),
        ("RHEL / Rocky / Alma",
        [
            new() { Pattern = @"\bSELinux is preventing\b", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\bavc:\s+denied\b", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"^(?:Error:|Problem:)|\b(No match for argument|conflicting requests|nothing provides|Permission denied)\b", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\bComplete!|\b(Nothing to do|Installed|Upgraded|success)\b", IsRegex = true, Foreground = "#7EE2A8", Bold = true },
            new() { Pattern = @"\bactive \((?:running|exited)\)", IsRegex = true, Foreground = "#7EE2A8", Bold = true },
            new() { Pattern = @"\b(?:inactive \(dead\)|failed \([^)]*\))", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b[\w@.:-]+\.(?:service|socket|timer|mount|target)\b", IsRegex = true, Foreground = "#79BBFF" },
            new() { Pattern = @"(?<![\w/])/(?:[\w.+-]+/)*[\w.+-]+", IsRegex = true, Foreground = "#79BBFF" },
            new() { Pattern = @"\b(error|fail(ed|ure)?|fatal|critical|denied|refused)\b", IsRegex = true, Foreground = "#FF7B72" },
            new() { Pattern = @"\b(warn(ing)?|deprecated|timeout)\b", IsRegex = true, Foreground = "#F5CD6B" },
            .. Addresses(),
        ]),
        ("Docker / Kubernetes",
        [
            new() { Pattern = @"\b(CrashLoopBackOff|ImagePullBackOff|ErrImagePull|OOMKilled|Evicted|CreateContainerConfigError|InvalidImageName|NotReady|Unhealthy|Failed|Error)\b|\bExited \([1-9]\d*\)", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(Pending|ContainerCreating|PodInitializing|Terminating|Restarting|Unknown|SchedulingDisabled)\b|\bInit:\d+/\d+", IsRegex = true, Foreground = "#F5CD6B", Bold = true },
            new() { Pattern = @"\b(Running|Completed|Succeeded|Ready|Bound|Active|healthy)\b|\bUp \d+ \w+|\bExited \(0\)", IsRegex = true, Foreground = "#7EE2A8", Bold = true },
            new() { Pattern = @"\b0/[1-9]\d*\b", IsRegex = true, Foreground = "#FF7B72" },
            new() { Pattern = @"\b\d+/\d+\b", IsRegex = true, Foreground = "#8BA3BF" },
            new() { Pattern = @"\b[0-9a-f]{12}\b", IsRegex = true, Foreground = "#8BA3BF" },
            new() { Pattern = @"\b(warn(ing)?|BackOff|timeout)\b", IsRegex = true, Foreground = "#F5CD6B" },
            .. Addresses(),
        ]),
        ("Nur Fehler und Warnungen",
        [
            new() { Pattern = @"\b(error|errors|fail(ed|ure)?|fatal|critical|denied|down)\b", IsRegex = true, Foreground = "#FF7B72", Bold = true },
            new() { Pattern = @"\b(warn(ing)?)\b", IsRegex = true, Foreground = "#F5CD6B", Bold = true },
        ]),
    ];

    /// <summary>IP-Adressen (mit Präfix/Port) und MAC-Adressen – in fast jeder Vorlage gleich.</summary>
    private static List<HighlightRule> Addresses() =>
    [
        new() { Pattern = @"\b(?:\d{1,3}\.){3}\d{1,3}(?:[:/]\d{1,5})?\b", IsRegex = true, Foreground = "#6FE0E8" },
        new() { Pattern = @"\b(?:[0-9a-fA-F]{2}[:-]){5}[0-9a-fA-F]{2}\b|\b(?:[0-9a-fA-F]{4}\.){2}[0-9a-fA-F]{4}\b", IsRegex = true, Foreground = "#CDA7FF" },
    ];
}
