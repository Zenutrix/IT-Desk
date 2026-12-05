using System.Globalization;

namespace ITDesk.Core;

/// <summary>
/// Weitere SSH-Einstellungen einer Sitzung (Schlüsseldatei, mehrere Jump-Hosts).
/// Als eigenes Objekt gespeichert, damit ältere Versionen die Sitzung weiterhin lesen können.
/// </summary>
public sealed class SshExtras
{
    /// <summary>Privater Schlüssel als Datei auf diesem Rechner (zusätzlich zum Schlüssel aus der Bibliothek).</summary>
    public string? KeyFilePath { get; set; }

    /// <summary>Jump-Hosts in Verbindungsreihenfolge (der erste wird direkt verbunden). Leer = <see cref="Entry.JumpHostId"/> gilt.</summary>
    public List<JumpHop> JumpHops { get; set; } = [];

    /// <summary>Ältere SSH-Verfahren erlauben (SHA-1, CBC, 3DES, hmac-md5, ssh-dss) – nur für alte Geräte, die nichts anderes können.</summary>
    public bool AllowLegacyAlgorithms { get; set; }

    public bool IsEmpty => string.IsNullOrWhiteSpace(KeyFilePath) && JumpHops.Count == 0 && !AllowLegacyAlgorithms;

    public SshExtras Clone()
    {
        var c = (SshExtras)MemberwiseClone();
        c.JumpHops = JumpHops.ConvertAll(h => h.Clone());
        return c;
    }
}

/// <summary>Ein Jump-Host: Verweis auf eine andere SSH-Sitzung oder direkt eingegeben („benutzer@host:port“).</summary>
public sealed class JumpHop
{
    public Guid? EntryId { get; set; }
    public string? Target { get; set; }

    public JumpHop Clone() => (JumpHop)MemberwiseClone();
}

/// <summary>Aufgelöster Jump-Host: Ziel und (bei Verweis) die zugehörige Sitzung für Passwort und Schlüssel.</summary>
public sealed record ResolvedHop(string Host, int Port, string? Username, Entry? Entry)
{
    public override string ToString() => $"{(Username is { Length: > 0 } u ? u + "@" : "")}{Host}{(Port != 22 ? ":" + Port.ToString(CultureInfo.InvariantCulture) : "")}";
}

/// <summary>Löst die Jump-Host-Kette einer Sitzung auf (wie OpenSSH ProxyJump, inkl. Jump-Hosts der Jump-Hosts).</summary>
public static class JumpChain
{
    public const int MaxHops = 8;

    /// <summary>Jump-Hosts einer Sitzung (ohne Rekursion), in Verbindungsreihenfolge.</summary>
    public static IReadOnlyList<JumpHop> HopsOf(Entry entry) =>
        entry.SshExtras is { JumpHops.Count: > 0 } x ? x.JumpHops
        : entry.JumpHostId is { } id ? [new JumpHop { EntryId = id }]
        : [];

    /// <summary>Kette auflösen; der erste Eintrag wird zuerst verbunden. Null bei Fehler (Text in <paramref name="error"/>).</summary>
    public static IReadOnlyList<ResolvedHop>? Resolve(Entry target, Func<Guid, Entry?> lookup, out string? error)
    {
        var result = new List<ResolvedHop>();
        var path = new HashSet<Guid> { target.Id };
        error = Expand(target, lookup, path, result);
        return error is null ? result : null;
    }

    private static string? Expand(Entry entry, Func<Guid, Entry?> lookup, HashSet<Guid> path, List<ResolvedHop> result)
    {
        foreach (var hop in HopsOf(entry))
        {
            if (hop.EntryId is { } id)
            {
                var e = lookup(id);
                if (e is null || e.Type != ConnectionType.Ssh) return $"Der Jump-Host von „{entry.Name}“ existiert nicht mehr oder ist keine SSH-Sitzung.";
                if (!LaunchGuard.IsSafeHost(e.Host)) return $"Der Jump-Host „{e.Name}“ hat keinen gültigen Host.";
                if (!path.Add(id)) return $"Die Jump-Hosts verweisen im Kreis (über „{e.Name}“).";
                if (Expand(e, lookup, path, result) is { } inner) return inner;
                path.Remove(id);
                result.Add(new ResolvedHop(e.Host!, e.Port ?? 22, e.Username, e));
            }
            else
            {
                if (!SshTarget.TryParse(hop.Target ?? "", out var user, out var host, out var port))
                    return $"Ungültiger Jump-Host „{hop.Target}“ (erwartet: benutzer@host:port).";
                result.Add(new ResolvedHop(host, port ?? 22, user, null));
            }
            if (result.Count > MaxHops) return $"Zu viele Jump-Hosts (höchstens {MaxHops}).";
        }
        return null;
    }
}

/// <summary>
/// Abweichende Terminal-Darstellung (pro Sitzung). Jedes Feld null = globale Einstellung verwenden.
/// Gilt für alle Terminal-Sitzungen (SSH, später Telnet/seriell).
/// </summary>
public sealed class TerminalProfile
{
    public string? FontFamily { get; set; }
    public double? FontSize { get; set; }
    /// <summary>Schlüssel des Farbschemas (siehe <c>TerminalThemes</c>).</summary>
    public string? Theme { get; set; }
    /// <summary>„Block“, „Underline“ oder „Bar“.</summary>
    public string? CursorStyle { get; set; }
    public bool? CursorBlink { get; set; }
    public int? Scrollback { get; set; }
    /// <summary>„Off“, „Visual“, „Sound“ oder „Both“.</summary>
    public string? Bell { get; set; }

    public bool IsEmpty => FontFamily is null && FontSize is null && Theme is null && CursorStyle is null
        && CursorBlink is null && Scrollback is null && Bell is null;

    public TerminalProfile Clone() => (TerminalProfile)MemberwiseClone();

    public const int MinScrollback = 500;
    public const int MaxScrollback = 100_000;
    public static readonly string[] CursorStyles = ["Block", "Underline", "Bar"];
    public static readonly string[] BellModes = ["Off", "Visual", "Sound", "Both"];

    /// <summary>Globale Werte mit der Sitzungs-Abweichung überlagern; Ergebnis ist vollständig und bereinigt.</summary>
    public static TerminalProfile Merge(TerminalProfile global, TerminalProfile? over) => new()
    {
        FontFamily = Pick(over?.FontFamily, global.FontFamily) ?? "Cascadia Mono",
        FontSize = Math.Clamp(over?.FontSize ?? global.FontSize ?? 14, 8, 32),
        Theme = Pick(over?.Theme, global.Theme) ?? "itdesk",
        CursorStyle = Known(over?.CursorStyle, CursorStyles) ?? Known(global.CursorStyle, CursorStyles) ?? "Block",
        CursorBlink = over?.CursorBlink ?? global.CursorBlink ?? true,
        Scrollback = Math.Clamp(over?.Scrollback ?? global.Scrollback ?? 5000, MinScrollback, MaxScrollback),
        Bell = Known(over?.Bell, BellModes) ?? Known(global.Bell, BellModes) ?? "Visual",
    };

    private static string? Pick(string? a, string? b) => !string.IsNullOrWhiteSpace(a) ? a.Trim() : !string.IsNullOrWhiteSpace(b) ? b.Trim() : null;

    private static string? Known(string? value, string[] allowed) =>
        value is null ? null : Array.Find(allowed, a => a.Equals(value, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Port-Weiterleitungen prüfen und im OpenSSH-Stil lesen/schreiben (-L/-R/-D).</summary>
public static class PortForwardSpec
{
    public const int MaxForwards = 50;

    /// <summary>Prüft eine Weiterleitung; null = in Ordnung, sonst Fehlertext.</summary>
    public static string? Validate(PortForward f)
    {
        ArgumentNullException.ThrowIfNull(f);
        if (string.IsNullOrWhiteSpace(f.BindAddress) || !LaunchGuard.IsSafeHost(f.BindAddress.Trim())) return "Ungültige Adresse zum Lauschen.";
        if (f.ListenPort is < 1 or > 65535) return "Der Port muss zwischen 1 und 65535 liegen.";
        if (f.Kind == PortForwardKind.Dynamic) return null;
        if (string.IsNullOrWhiteSpace(f.TargetHost) || !LaunchGuard.IsSafeHost(f.TargetHost.Trim())) return "Bitte einen gültigen Ziel-Host angeben.";
        if (f.TargetPort is not (>= 1 and <= 65535)) return "Der Ziel-Port muss zwischen 1 und 65535 liegen.";
        return null;
    }

    /// <summary>Doppelte Ports (gleiche Art, Adresse und Port) finden.</summary>
    public static string? ValidateAll(IReadOnlyList<PortForward> forwards)
    {
        if (forwards.Count > MaxForwards) return $"Höchstens {MaxForwards} Weiterleitungen.";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in forwards)
        {
            if (Validate(f) is { } err) return $"{f}: {err}";
            var side = f.Kind == PortForwardKind.Remote ? "R" : "L";
            if (!seen.Add($"{side}|{f.BindAddress.Trim()}|{f.ListenPort}")) return $"Port {f.ListenPort} ist doppelt belegt.";
        }
        return null;
    }

    /// <summary>
    /// Liest eine Angabe wie bei OpenSSH: „-L [bind:]port:host:hostport“, „-R [bind:]port:host:hostport“, „-D [bind:]port“.
    /// Ohne Präfix gilt -L (bzw. -D, wenn nur ein Port angegeben ist). IPv6 in eckigen Klammern.
    /// </summary>
    public static bool TryParse(string? text, out PortForward? forward, out string? error)
    {
        forward = null;
        error = null;
        var s = (text ?? "").Trim();
        if (s.Length == 0) { error = "Leere Angabe."; return false; }

        PortForwardKind? kind = null;
        if (s.Length >= 2 && s[0] == '-' && char.ToUpperInvariant(s[1]) is 'L' or 'R' or 'D')
        {
            kind = char.ToUpperInvariant(s[1]) switch { 'R' => PortForwardKind.Remote, 'D' => PortForwardKind.Dynamic, _ => PortForwardKind.Local };
            s = s[2..].Trim();
        }

        var parts = SplitColons(s);
        if (parts is null) { error = "Ungültige eckige Klammern."; return false; }
        kind ??= parts.Count <= 2 ? PortForwardKind.Dynamic : PortForwardKind.Local;

        var f = new PortForward { Kind = kind.Value };
        if (kind == PortForwardKind.Dynamic)
        {
            if (parts.Count is not (1 or 2)) { error = "Erwartet: -D [adresse:]port"; return false; }
            if (parts.Count == 2) f.BindAddress = parts[0];
            if (!Port(parts[^1], out var p)) { error = "Ungültiger Port."; return false; }
            f.ListenPort = p;
        }
        else
        {
            if (parts.Count is not (3 or 4)) { error = $"Erwartet: -{(kind == PortForwardKind.Remote ? 'R' : 'L')} [adresse:]port:ziel:zielport"; return false; }
            var i = 0;
            if (parts.Count == 4) f.BindAddress = parts[i++];
            if (!Port(parts[i++], out var lp)) { error = "Ungültiger Port."; return false; }
            f.ListenPort = lp;
            f.TargetHost = parts[i++];
            if (!Port(parts[i], out var tp)) { error = "Ungültiger Ziel-Port."; return false; }
            f.TargetPort = tp;
        }
        if (f.BindAddress is "*" or "") f.BindAddress = "0.0.0.0";
        if (f.BindAddress == "localhost") f.BindAddress = "127.0.0.1";

        error = Validate(f);
        if (error is not null) return false;
        forward = f;
        return true;
    }

    /// <summary>OpenSSH-Schreibweise (Gegenstück zu <see cref="TryParse"/>).</summary>
    public static string Format(PortForward f)
    {
        static string H(string h) => h.Contains(':') && !h.StartsWith('[') ? $"[{h}]" : h;
        var listen = $"{H(f.BindAddress)}:{f.ListenPort.ToString(CultureInfo.InvariantCulture)}";
        return f.Kind switch
        {
            PortForwardKind.Dynamic => $"-D {listen}",
            PortForwardKind.Remote => $"-R {listen}:{H(f.TargetHost ?? "")}:{f.TargetPort?.ToString(CultureInfo.InvariantCulture)}",
            _ => $"-L {listen}:{H(f.TargetHost ?? "")}:{f.TargetPort?.ToString(CultureInfo.InvariantCulture)}",
        };
    }

    private static bool Port(string text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;

    private static List<string>? SplitColons(string s)
    {
        var parts = new List<string>();
        var i = 0;
        while (i <= s.Length)
        {
            if (i < s.Length && s[i] == '[')
            {
                var end = s.IndexOf(']', i);
                if (end < 0) return null;
                parts.Add(s[(i + 1)..end]);
                i = end + 1;
                if (i < s.Length && s[i] != ':') return null;
                i++;
                continue;
            }
            var colon = s.IndexOf(':', i);
            if (colon < 0) { parts.Add(s[i..]); break; }
            parts.Add(s[i..colon]);
            i = colon + 1;
        }
        return parts;
    }
}
