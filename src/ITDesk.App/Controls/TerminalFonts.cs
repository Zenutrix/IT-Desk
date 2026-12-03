using Avalonia.Media;

namespace ITDesk.App.Controls;

/// <summary>Schriftarten für das Terminal (nur Festbreite).</summary>
public static class TerminalFonts
{
    private const string Fallback = "Cascadia Mono, Consolas, Menlo, SF Mono, DejaVu Sans Mono, Liberation Mono, monospace";

    public const string Default = Fallback;

    private static readonly string[] Known =
    [
        "Cascadia Mono", "Cascadia Code", "Consolas", "Lucida Console", "Courier New",
        "JetBrains Mono", "Fira Code", "Fira Mono", "Source Code Pro", "Hack", "IBM Plex Mono", "Roboto Mono", "Ubuntu Mono",
        "Menlo", "SF Mono", "Monaco", "DejaVu Sans Mono", "Liberation Mono", "Noto Sans Mono",
    ];

    /// <summary>Installierte Festbreitenschriften (bekannte Namen, die auf diesem System vorhanden sind).</summary>
    public static IReadOnlyList<string> Installed()
    {
        var installed = new HashSet<string>(FontManager.Current.SystemFonts.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
        var list = Known.Where(installed.Contains).ToList();
        // Weitere Schriften mit „Mono“ im Namen
        list.AddRange(installed.Where(n => n.Contains("Mono", StringComparison.OrdinalIgnoreCase) && !list.Contains(n, StringComparer.OrdinalIgnoreCase)).Order());
        return list.Count > 0 ? list : ["Cascadia Mono"];
    }

    /// <summary>Gewählte Schrift mit Ausweichschriften, falls sie fehlt.</summary>
    public static string WithFallback(string? family) =>
        string.IsNullOrWhiteSpace(family) ? Fallback : $"{family.Trim()}, {Fallback}";
}
