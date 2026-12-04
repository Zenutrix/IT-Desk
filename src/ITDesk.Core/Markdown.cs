using System.Text;

namespace ITDesk.Core;

/// <summary>
/// Schlanker Markdown-Leser für Dokument-Einträge (Teilmenge von CommonMark/GFM): Überschriften, Absätze,
/// Listen (auch Aufgaben „[ ]“/„[x]“), Zitate, Codeblöcke, Trennlinien, Tabellen; im Text **fett**, *kursiv*,
/// `Code`, ~~durchgestrichen~~ und [Links](https://…). Kein HTML – Inhalte werden nie als Markup ausgeführt.
/// </summary>
public static class Markdown
{
    public static IReadOnlyList<MdBlock> Parse(string? text)
    {
        var blocks = new List<MdBlock>();
        if (string.IsNullOrEmpty(text)) return blocks;
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var paragraph = new List<string>();

        void Flush()
        {
            if (paragraph.Count == 0) return;
            blocks.Add(new MdParagraph(ParseInline(string.Join(" ", paragraph.Select(l => l.Trim())))));
            paragraph.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            var indent = line.Length - trimmed.Length;

            if (trimmed.Length == 0) { Flush(); continue; }

            // Codeblock ``` … ```
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                Flush();
                var fence = trimmed[..3];
                var code = new StringBuilder();
                for (i++; i < lines.Length && !lines[i].TrimStart().StartsWith(fence, StringComparison.Ordinal); i++)
                    code.Append(lines[i]).Append('\n');
                blocks.Add(new MdCode(code.ToString().TrimEnd('\n')));
                continue;
            }

            // Überschrift
            if (trimmed[0] == '#')
            {
                var level = trimmed.TakeWhile(c => c == '#').Count();
                if (level <= 6 && (trimmed.Length == level || trimmed[level] == ' '))
                {
                    Flush();
                    blocks.Add(new MdHeading(level, ParseInline(trimmed[level..].Trim().TrimEnd('#').TrimEnd())));
                    continue;
                }
            }

            // Trennlinie
            var compact = trimmed.Replace(" ", "");
            if (compact.Length >= 3 && (compact.All(c => c == '-') || compact.All(c => c == '*') || compact.All(c => c == '_')))
            {
                Flush();
                blocks.Add(new MdRule());
                continue;
            }

            // Zitat
            if (trimmed[0] == '>')
            {
                Flush();
                var quote = new List<string>();
                for (; i < lines.Length && lines[i].TrimStart().StartsWith('>'); i++) quote.Add(lines[i].TrimStart()[1..].Trim());
                i--;
                blocks.Add(new MdQuote(ParseInline(string.Join(" ", quote))));
                continue;
            }

            // Tabelle: Kopf | Trennzeile |---|
            if (trimmed.Contains('|') && i + 1 < lines.Length && IsTableSeparator(lines[i + 1]))
            {
                Flush();
                var rows = new List<IReadOnlyList<IReadOnlyList<MdInline>>> { SplitRow(trimmed) };
                for (i += 2; i < lines.Length && lines[i].Contains('|') && lines[i].Trim().Length > 0; i++) rows.Add(SplitRow(lines[i].Trim()));
                i--;
                blocks.Add(new MdTable(rows));
                continue;
            }

            // Listen
            if (ListMarker(trimmed) is { } marker)
            {
                Flush();
                var content = trimmed[marker.Length..];
                bool? done = null;
                if (content.StartsWith("[ ] ", StringComparison.Ordinal)) { done = false; content = content[4..]; }
                else if (content.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase)) { done = true; content = content[4..]; }
                var ordered = char.IsAsciiDigit(marker[0]);
                blocks.Add(new MdListItem(ordered ? marker.TrimEnd().TrimEnd('.', ')') : null, indent / 2, done, ParseInline(content.Trim())));
                continue;
            }

            paragraph.Add(line);
        }
        Flush();
        return blocks;
    }

    private static string? ListMarker(string s)
    {
        if (s.Length >= 2 && s[0] is '-' or '*' or '+' && s[1] == ' ') return s[..2];
        var digits = s.TakeWhile(char.IsAsciiDigit).Count();
        if (digits is > 0 and <= 9 && s.Length > digits + 1 && s[digits] is '.' or ')' && s[digits + 1] == ' ') return s[..(digits + 2)];
        return null;
    }

    private static bool IsTableSeparator(string line)
    {
        var t = line.Trim();
        return t.Contains('-') && t.Contains('|') && t.All(c => c is '|' or '-' or ':' or ' ');
    }

    private static IReadOnlyList<IReadOnlyList<MdInline>> SplitRow(string row)
    {
        var t = row.Trim();
        if (t.StartsWith('|')) t = t[1..];
        if (t.EndsWith('|')) t = t[..^1];
        return [.. t.Split('|').Select(c => ParseInline(c.Trim()))];
    }

    /// <summary>Text mit Hervorhebungen in Abschnitte zerlegen.</summary>
    public static IReadOnlyList<MdInline> ParseInline(string text)
    {
        var result = new List<MdInline>();
        Parse(text, MdStyle.None, result);
        return result;
    }

    private static void Parse(string text, MdStyle style, List<MdInline> output)
    {
        var plain = new StringBuilder();
        void Emit()
        {
            if (plain.Length > 0) output.Add(new MdInline(plain.ToString(), style));
            plain.Clear();
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && "\\`*_[]()#+-.!~|>".Contains(text[i + 1]))
            {
                plain.Append(text[++i]);
                continue;
            }
            if (c == '`' && text.IndexOf('`', i + 1) is var end and > 0)
            {
                Emit();
                output.Add(new MdInline(text[(i + 1)..end], style | MdStyle.Code));
                i = end;
                continue;
            }
            if (c == '[' && TryLink(text, i, out var label, out var url, out var next))
            {
                Emit();
                output.Add(new MdInline(label, style | MdStyle.Link, url));
                i = next - 1;
                continue;
            }
            if (TryDelimited(text, i, "**", out var inner, out next) || TryDelimited(text, i, "__", out inner, out next))
            {
                Emit();
                Parse(inner, style | MdStyle.Bold, output);
                i = next - 1;
                continue;
            }
            if (TryDelimited(text, i, "~~", out inner, out next))
            {
                Emit();
                Parse(inner, style | MdStyle.Strike, output);
                i = next - 1;
                continue;
            }
            if ((c == '*' || (c == '_' && (i == 0 || !char.IsLetterOrDigit(text[i - 1])))) && TryDelimited(text, i, c.ToString(), out inner, out next))
            {
                Emit();
                Parse(inner, style | MdStyle.Italic, output);
                i = next - 1;
                continue;
            }
            plain.Append(c);
        }
        Emit();
    }

    private static bool TryDelimited(string text, int start, string delimiter, out string inner, out int next)
    {
        inner = "";
        next = start;
        if (string.CompareOrdinal(text, start, delimiter, 0, delimiter.Length) != 0) return false;
        var from = start + delimiter.Length;
        if (from >= text.Length || char.IsWhiteSpace(text[from])) return false;
        var end = text.IndexOf(delimiter, from, StringComparison.Ordinal);
        if (end <= from || char.IsWhiteSpace(text[end - 1])) return false;
        inner = text[from..end];
        next = end + delimiter.Length;
        return true;
    }

    private static bool TryLink(string text, int start, out string label, out string url, out int next)
    {
        label = url = "";
        next = start;
        var close = text.IndexOf("](", start + 1, StringComparison.Ordinal);
        if (close < 0) return false;
        var end = text.IndexOf(')', close + 2);
        if (end < 0) return false;
        label = text[(start + 1)..close];
        url = text[(close + 2)..end].Trim();
        next = end + 1;
        return label.Length > 0 && !label.Contains('[') && url.Length > 0;
    }

    /// <summary>Nur sichere Ziele für Links (http, https, mailto).</summary>
    public static bool IsSafeLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "mailto";
}

[Flags]
public enum MdStyle { None = 0, Bold = 1, Italic = 2, Code = 4, Strike = 8, Link = 16 }

public sealed record MdInline(string Text, MdStyle Style, string? Url = null);

public abstract record MdBlock;
public sealed record MdHeading(int Level, IReadOnlyList<MdInline> Inlines) : MdBlock;
public sealed record MdParagraph(IReadOnlyList<MdInline> Inlines) : MdBlock;
/// <param name="Number">Nummer bei nummerierten Listen, sonst null.</param>
/// <param name="Checked">Aufgabe: erledigt/offen; null = normaler Punkt.</param>
public sealed record MdListItem(string? Number, int Level, bool? Checked, IReadOnlyList<MdInline> Inlines) : MdBlock;
public sealed record MdQuote(IReadOnlyList<MdInline> Inlines) : MdBlock;
public sealed record MdCode(string Text) : MdBlock;
public sealed record MdRule : MdBlock;
public sealed record MdTable(IReadOnlyList<IReadOnlyList<IReadOnlyList<MdInline>>> Rows) : MdBlock;
