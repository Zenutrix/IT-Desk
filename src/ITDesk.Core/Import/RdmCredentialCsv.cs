using System.Text;
using System.Text.RegularExpressions;

namespace ITDesk.Core.Import;

/// <summary>Zugangsdaten eines Eintrags aus dem CSV-Export von RDM („Export vault (.csv)“).</summary>
public sealed record RdmCsvCredential(Guid? Id, string Group, string Name, string? UserName, string? Domain, string? Password);

/// <summary>Gelesene Zugangsdaten oder ein Grund, warum die Datei nicht passt.</summary>
public sealed record RdmCsvResult(IReadOnlyList<RdmCsvCredential> Credentials, string? Issue);

/// <summary>Ergebnis der Zuordnung zu den Einträgen aus der .rdm.</summary>
/// <param name="Passwords">Einträge, die ein Passwort bekommen haben.</param>
/// <param name="Unmatched">CSV-Zeilen mit Zugangsdaten, die keinem Eintrag eindeutig zugeordnet werden konnten.</param>
public sealed record RdmMergeResult(int Passwords, int Unmatched);

/// <summary>
/// Liest den CSV-Export von RDM und ergänzt damit die Zugangsdaten der Vorschau aus der .rdm-Datei.
/// Übernommen werden nur Benutzername, Domäne und Passwort; alles andere kommt aus der .rdm. Von Devolutions wird
/// nichts übernommen außer den Werten selbst – gespeichert wird ausschließlich in IT-Desks eigener Verschlüsselung.
/// </summary>
public static partial class RdmCredentialCsv
{
    /// <summary>Größer ist kein Eintrags-Export (Schutz vor versehentlich gewählten Riesendateien).</summary>
    public const long MaxFileBytes = 50L * 1024 * 1024;

    private const string NotRdmCsv = "Das ist kein CSV-Export aus RDM (Spalten „Name“ und „CredentialPassword“ fehlen).";

    [GeneratedRegex(@"[?&]Session=([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})")]
    private static partial Regex SessionId();

    public static RdmCsvResult ReadFile(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxFileBytes)
            return new([], $"Die Datei ist zu groß ({info.Length / 1024 / 1024} MB, höchstens {MaxFileBytes / 1024 / 1024} MB).");
        using var stream = File.OpenRead(path);
        return Read(stream);
    }

    public static RdmCsvResult Read(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        var firstLine = text.AsSpan(0, Math.Max(0, text.IndexOfAny(['\r', '\n']) is var nl and >= 0 ? nl : text.Length));
        // RDM trennt mit Komma; mit Excel bearbeitete Dateien haben im deutschen Raum oft Semikolon.
        var separator = firstLine.Count(';') > firstLine.Count(',') ? ';' : ',';
        var rows = Parse(text, separator);
        if (rows.Count == 0) return new([], NotRdmCsv);

        var header = rows[0].Select(h => h.Trim()).ToList();
        int Col(string name) => header.FindIndex(h => h.Equals(name, StringComparison.OrdinalIgnoreCase));
        int name = Col("Name"), group = Col("Group"), user = Col("CredentialUserName"), domain = Col("CredentialDomain"),
            password = Col("CredentialPassword"), url = Col("WebUrl"), type = Col("ConnectionType");
        if (name < 0 || password < 0) return new([], NotRdmCsv);

        var result = new List<RdmCsvCredential>();
        foreach (var row in rows.Skip(1))
        {
            string? Cell(int i) => i >= 0 && i < row.Count && row[i].Length > 0 ? row[i] : null;
            var u = Cell(user)?.Trim();
            var d = Cell(domain)?.Trim();
            var p = Cell(password); // Passwörter nicht trimmen – Leerzeichen können dazugehören
            if (u is null && d is null && p is null) continue; // Ordner und Einträge ohne Zugangsdaten
            Guid? id = Cell(url) is { } link && SessionId().Match(link) is { Success: true } m ? Guid.Parse(m.Groups[1].Value) : null;
            result.Add(new RdmCsvCredential(id, NormalizeGroup(Cell(group)), Cell(name)?.Trim() ?? "", u, d, p));
        }
        return new(result, null);
    }

    /// <summary>
    /// Zugangsdaten den Einträgen zuordnen: über die RDM-Kennung, sonst nur bei eindeutigem Ordner + Namen auf beiden Seiten.
    /// Was die .rdm schon enthält (Benutzer, Domäne), bleibt; ungültige Benutzernamen werden nicht übernommen.
    /// </summary>
    public static RdmMergeResult Merge(RdmImportResult import, IReadOnlyList<RdmCsvCredential> credentials)
    {
        var items = import.Items.Where(i => i.Entry is not null).ToList();
        var byId = items.Where(i => i.SourceId is not null).GroupBy(i => i.SourceId!.Value)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        var byName = items.GroupBy(i => Key(i.FolderPath, i.Name)).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        var csvNameCount = credentials.GroupBy(c => Key(c.Group, c.Name)).ToDictionary(g => g.Key, g => g.Count());

        int passwords = 0, unmatched = 0;
        foreach (var cred in credentials)
        {
            RdmImportItem? item = null;
            if (cred.Id is { } id) byId.TryGetValue(id, out item);
            var key = Key(cred.Group, cred.Name);
            if (item is null && csvNameCount[key] == 1) byName.TryGetValue(key, out item);
            if (item is null) { unmatched++; continue; }

            var entry = item.Entry!;
            if (string.IsNullOrEmpty(entry.Username) && cred.UserName is { } u && ConnectionTypeInfo.HasUsername(entry.Type))
            {
                if (LaunchGuard.IsSafeUser(u)) entry.Username = u;
                else item.Issues.Add("Benutzername aus dem CSV-Export enthält unzulässige Zeichen und wurde nicht übernommen.");
            }
            if (string.IsNullOrEmpty(entry.Domain) && cred.Domain is { } d) entry.Domain = d;
            if (cred.Password is { } p && item.Password is null)
            {
                item.Password = p;
                item.Issues.RemoveAll(i => i.StartsWith(RdmImport.EncryptedPasswordIssue, StringComparison.Ordinal));
                passwords++;
            }
        }
        if (passwords > 0 || credentials.Count > 0)
            import.FileNotes.RemoveAll(n => n.StartsWith(RdmImport.NoCredentialsNote, StringComparison.Ordinal));
        return new(passwords, unmatched);
    }

    private static string Key(string folder, string name) => $"{NormalizeGroup(folder).ToLowerInvariant()}\n{name.Trim().ToLowerInvariant()}";

    private static string NormalizeGroup(string? group) =>
        group is null ? "" : string.Join('\\', group.Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>CSV nach RFC 4180: Anführungszeichen, verdoppelte Anführungszeichen, Trenner und Zeilenumbrüche in Feldern.</summary>
    private static List<List<string>> Parse(string text, char separator)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else quoted = false;
                }
                else field.Append(ch);
            }
            else if (ch == '"' && field.Length == 0) quoted = true;
            else if (ch == separator) { row.Add(field.ToString()); field.Clear(); }
            else if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                if (row.Count > 1 || row[0].Length > 0) rows.Add(row);
                row = [];
            }
            else field.Append(ch);
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            if (row.Count > 1 || row[0].Length > 0) rows.Add(row);
        }
        return rows;
    }
}
