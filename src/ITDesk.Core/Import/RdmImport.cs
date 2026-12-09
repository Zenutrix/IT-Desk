using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace ITDesk.Core.Import;

/// <summary>Wie ein Eintrag übernommen würde.</summary>
public enum ImportStatus
{
    /// <summary>Vollständig.</summary>
    Ok,
    /// <summary>Übernommen, aber etwas fehlt (siehe <see cref="RdmImportItem.Issues"/>).</summary>
    Partial,
    /// <summary>Nicht übernommen.</summary>
    Skipped,
}

/// <summary>Ein Eintrag aus dem RDM-Export, wie er in IT-Desk ankäme.</summary>
public sealed class RdmImportItem
{
    public required string Name { get; init; }

    /// <summary>Ordnerpfad relativ zum Importordner, Teile mit „\“ getrennt; leer = direkt im Importordner.</summary>
    public required string FolderPath { get; init; }

    /// <summary>Typ, wie er in RDM hieß.</summary>
    public required string SourceType { get; init; }

    /// <summary>Neuer Eintrag (noch ohne Ordner); null = wird übersprungen.</summary>
    public Entry? Entry { get; init; }

    /// <summary>Passwort, nur wenn es im Export im Klartext stand.</summary>
    public string? Password { get; init; }

    public List<string> Issues { get; } = [];

    public ImportStatus Status => Entry is null ? ImportStatus.Skipped : Issues.Count > 0 ? ImportStatus.Partial : ImportStatus.Ok;
}

/// <summary>Ergebnis des Lesens: Vorschau, nichts ist geschrieben.</summary>
public sealed class RdmImportResult
{
    /// <summary>Alle Ordnerpfade (Eltern vor Kindern), Teile mit „\“ getrennt.</summary>
    public List<string> FolderPaths { get; } = [];
    public List<RdmImportItem> Items { get; } = [];

    /// <summary>Probleme mit der Datei als Ganzes (z. B. verschlüsselt, kein RDM-Export).</summary>
    public List<string> FileIssues { get; } = [];

    public bool CanImport => FileIssues.Count == 0 && Items.Any(i => i.Entry is not null);
    public int OkCount => Items.Count(i => i.Status == ImportStatus.Ok);
    public int PartialCount => Items.Count(i => i.Status == ImportStatus.Partial);
    public int SkippedCount => Items.Count(i => i.Status == ImportStatus.Skipped);
}

/// <summary>
/// Liest eine RDM-Exportdatei (<c>.rdm</c>/<c>.xml</c>, ohne Hauptschlüssel) – „Sicherheit zuerst“:
/// <list type="bullet">
/// <item>Nur lesen; geschrieben wird erst nach Bestätigung (in der Oberfläche).</item>
/// <item>Keine DTDs, keine externen Verweise, Größengrenze.</item>
/// <item>Ausführbares (Befehle, Skripte, Makros, Ereignisse) wird nie übernommen, nur gemeldet.</item>
/// <item>Von RDM verschleierte Passwörter („Safe…“) werden nicht entschlüsselt, nur gemeldet.</item>
/// <item>Werte nicht übernommener Felder erscheinen nie im Bericht – nur ihre Namen (sie könnten Geheimnisse enthalten).</item>
/// </list>
/// Das Format ist nicht offiziell dokumentiert; was nicht erkannt wird, landet als Problem in der Vorschau.
/// </summary>
public static class RdmImport
{
    public const long MaxFileBytes = 50L * 1024 * 1024;

    private const string NotReadable =
        "Die Datei ist kein lesbarer RDM-Export. Ist sie mit einem Hauptschlüssel verschlüsselt? Dann in RDM erneut über Datei → Export " +
        "als .rdm exportieren, ohne Hauptschlüssel, und die Datei danach sicher löschen.";

    // Felder, die nur Verwaltungsinformation von RDM sind: kein Verlust, keine Meldung.
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "AppVersion", "ID", "Stamp", "CreationDateTime", "CreatedBy", "UpdateDateTime", "UpdatedBy", "UpdatedByUserName", "CreatedByUserName",
        "SortPriority", "RepositoryID", "GroupTab", "ImageName", "DataEntryConnectionType",
    };

    public static RdmImportResult ReadFile(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxFileBytes)
        {
            var r = new RdmImportResult();
            r.FileIssues.Add($"Die Datei ist zu groß ({info.Length / 1024 / 1024} MB, höchstens {MaxFileBytes / 1024 / 1024} MB).");
            return r;
        }
        using var stream = File.OpenRead(path);
        return Read(stream);
    }

    public static RdmImportResult Read(Stream stream)
    {
        var result = new RdmImportResult();
        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxFileBytes,
                MaxCharactersFromEntities = 0,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
            };
            using var reader = XmlReader.Create(stream, settings);
            doc = XDocument.Load(reader, LoadOptions.None);
        }
        catch (XmlException)
        {
            result.FileIssues.Add(NotReadable);
            return result;
        }

        var root = doc.Root;
        var connections = root?.Element("Connections");
        if (root is null || root.Name.LocalName != "RDMExport" || connections is null)
        {
            result.FileIssues.Add(NotReadable);
            return result;
        }

        var folders = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in connections.Elements("Connection"))
        {
            var type = Text(c, "ConnectionType") ?? "";
            var group = NormalizePath(Text(c, "Group"));
            if (type.Equals("Group", StringComparison.OrdinalIgnoreCase))
            {
                // Ordner: „Group“ ist sein eigener vollständiger Pfad.
                AddFolder(folders, group.Length > 0 ? group : NormalizePath(Text(c, "Name")));
                continue;
            }
            var item = ReadConnection(c, type, group);
            if (item.FolderPath.Length > 0) AddFolder(folders, item.FolderPath);
            result.Items.Add(item);
        }
        // Sortiert nach Pfad: Eltern stehen immer vor ihren Kindern.
        result.FolderPaths.AddRange(folders);
        if (result.Items.Count == 0 && result.FolderPaths.Count == 0)
            result.FileIssues.Add("Der Export enthält keine Einträge.");
        return result;
    }

    private static RdmImportItem ReadConnection(XElement c, string sourceType, string folder)
    {
        var name = Text(c, "Name");
        var target = MapType(sourceType);
        var handled = new HashSet<XElement>();
        void Use(XElement? e) { if (e is not null) handled.Add(e); }
        Use(c.Element("Name"));
        Use(c.Element("ConnectionType"));
        Use(c.Element("Group"));

        if (target is not { } t)
        {
            var skipped = new RdmImportItem { Name = name ?? "(ohne Namen)", FolderPath = folder, SourceType = sourceType };
            skipped.Issues.Add($"Typ „{sourceType}“ wird (noch) nicht unterstützt – nicht übernommen.");
            return skipped;
        }

        var entry = new Entry { Name = name ?? "(ohne Namen)", Type = t.Type };
        string? password = null;
        var issues = new List<string>();
        if (name is null) issues.Add("Ohne Namen in RDM – als „(ohne Namen)“ angelegt.");
        if (t.Note is not null) issues.Add(t.Note);

        // Adresse: je nach Typ in „Url“ oder in einem Unterelement (Terminal, VNC …).
        var sub = SubElements(c).ToList();
        var urlEl = c.Element("Url");
        Use(urlEl);
        var hostEl = sub.Select(s => s.Element("Host")).FirstOrDefault(e => e is not null);
        Use(hostEl);
        var portEl = sub.Select(s => s.Element("Port")).FirstOrDefault(e => e is not null);
        Use(portEl);

        if (t.Type == ConnectionType.Web)
        {
            entry.Url = Value(urlEl) ?? Value(hostEl);
        }
        else if ((Value(hostEl) ?? Value(urlEl)) is { } address)
        {
            var (host, port) = SplitHostPort(address);
            if (LaunchGuard.IsSafeHost(host)) entry.Host = host;
            else issues.Add("Host ist ungültig und wurde nicht übernommen – bitte nachtragen.");
            entry.Port = port;
        }
        if (Value(portEl) is { } portText)
        {
            if (int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && LaunchGuard.IsValidPort(p)) entry.Port = p;
            else issues.Add("Port ist ungültig und wurde nicht übernommen.");
        }
        if (entry.Port is { } port2 && port2 == ConnectionTypeInfo.DefaultPort(t.Type)) entry.Port = null;

        // Zugangsdaten: oben, in „Credentials“ oder im Typ-Unterelement.
        var userEl = FindFirst(c, "UserName", "Username", "User");
        Use(userEl);
        if (Value(userEl) is { } user)
        {
            if (LaunchGuard.IsSafeUser(user)) entry.Username = user;
            else issues.Add("Benutzername enthält unzulässige Zeichen und wurde nicht übernommen.");
        }
        var domainEl = FindFirst(c, "Domain");
        Use(domainEl);
        entry.Domain = Value(domainEl);
        var pwEl = FindFirst(c, "Password");
        Use(pwEl);
        password = Value(pwEl);

        var descEl = c.Element("Description");
        Use(descEl);
        entry.Description = Value(descEl);

        var embeddedEl = c.Element("OpenEmbedded");
        Use(embeddedEl);
        if (Value(embeddedEl) is "false" or "False")
        {
            if (t.Type == ConnectionType.Rdp) entry.RdpExternal = true;
            else if (EntryOptions.SupportsLaunchExternal(t.Type)) entry.SetBool(EntryOptions.LaunchExternal, true);
            else if (t.Type == ConnectionType.Web) entry.SetBool(EntryOptions.WebExternal, true);
        }

        // Alles Übrige prüfen: Geheimnisse, Ausführbares, sonstige nicht übernommene Felder (nur Namen melden).
        var secret = new SortedSet<string>(StringComparer.Ordinal);
        var exec = new SortedSet<string>(StringComparer.Ordinal);
        var other = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var leaf in c.Descendants().Where(e => !e.HasElements))
        {
            if (handled.Contains(leaf) || Ignored.Contains(leaf.Name.LocalName) || IsDefault(leaf.Value)) continue;
            var n = leaf.Name.LocalName;
            if (IsSecret(n)) secret.Add(n);
            else if (IsExecutable(leaf)) exec.Add(n);
            else other.Add(Path(leaf, c));
        }
        if (secret.Count > 0)
            issues.Add(password is null && secret.Any(s => s.Contains("Password", StringComparison.OrdinalIgnoreCase))
                ? $"Passwort ist von RDM verschlüsselt ({string.Join(", ", secret)}) und wird nicht übernommen – bitte nachtragen."
                : $"Weitere Geheimnisse nicht übernommen: {string.Join(", ", secret)}.");
        if (exec.Count > 0) issues.Add($"Ausführbares nicht übernommen (Sicherheit): {string.Join(", ", exec)}.");
        if (other.Count > 0) issues.Add($"Nicht übernommene Einstellungen: {string.Join(", ", other)}.");

        var item = new RdmImportItem { Name = entry.Name, FolderPath = folder, SourceType = sourceType, Entry = entry, Password = password };
        item.Issues.AddRange(issues);
        return item;
    }

    private sealed record Target(ConnectionType Type, string? Note = null);

    private static Target? MapType(string rdmType) => rdmType.ToLowerInvariant() switch
    {
        "rdpconfigured" or "rdp" or "rdpfilename" => new(ConnectionType.Rdp),
        "sshshell" or "ssh" or "putty" => new(ConnectionType.Ssh),
        "sftp" => new(ConnectionType.Ssh, "Als SSH-Sitzung angelegt – Dateien über „Dateien (SFTP)“ im Kontextmenü."),
        "telnet" => new(ConnectionType.Telnet),
        "webbrowser" or "web" => new(ConnectionType.Web),
        "vnc" => new(ConnectionType.Vnc),
        "teamviewer" => new(ConnectionType.TeamViewer),
        "anydesk" => new(ConnectionType.AnyDesk),
        "credential" or "credentials" => new(ConnectionType.Credential),
        "dataentry" => new(ConnectionType.Credential, "Als Zugangsdaten angelegt (RDM-Datensatz)."),
        "powershellremoteconsole" or "powershell" => new(ConnectionType.PowerShell),
        "ftp" or "ftpnative" => new(ConnectionType.Ftp),
        "splashtop" => new(ConnectionType.Splashtop),
        "rustdesk" => new(ConnectionType.RustDesk),
        "chromeremotedesktop" => new(ConnectionType.ChromeRemoteDesktop),
        "x2go" => new(ConnectionType.X2Go),
        "nomachine" => new(ConnectionType.NoMachine),
        "citrix" or "ica" => new(ConnectionType.Citrix),
        "winbox" => new(ConnectionType.WinBox),
        _ => null,
    };

    // Unterelemente, in denen RDM typabhängige Einstellungen ablegt (RDP, Terminal, VNC, Credentials …).
    private static IEnumerable<XElement> SubElements(XElement c) => c.Elements().Where(e => e.HasElements);

    private static XElement? FindFirst(XElement c, params string[] names)
    {
        foreach (var n in names)
            if (c.Element(n) is { } top && !top.HasElements) return top;
        foreach (var s in SubElements(c))
            foreach (var n in names)
                if (s.Element(n) is { } e && !e.HasElements) return e;
        return null;
    }

    private static bool IsSecret(string name) =>
        name.Contains("Password", StringComparison.OrdinalIgnoreCase) || name.Contains("PassPhrase", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Secret", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Safe", StringComparison.OrdinalIgnoreCase)
        || name.Contains("PrivateKey", StringComparison.OrdinalIgnoreCase) || name.Contains("Token", StringComparison.OrdinalIgnoreCase);

    private static bool IsExecutable(XElement leaf)
    {
        foreach (var e in leaf.AncestorsAndSelf())
        {
            var n = e.Name.LocalName;
            if (n is "Connection") break;
            if (n.Contains("Command", StringComparison.OrdinalIgnoreCase) || n.Contains("Script", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Macro", StringComparison.OrdinalIgnoreCase) || n.Contains("Event", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Program", StringComparison.OrdinalIgnoreCase) || n.Contains("Executable", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Arguments", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsDefault(string value)
    {
        var v = value.Trim();
        return v.Length == 0 || v is "false" or "False" or "0" or "00000000-0000-0000-0000-000000000000" or "Default";
    }

    private static string Path(XElement leaf, XElement connection) =>
        string.Join("/", leaf.AncestorsAndSelf().TakeWhile(e => e != connection).Reverse().Select(e => e.Name.LocalName));

    private static string? Text(XElement c, string name) => Value(c.Element(name));

    private static string? Value(XElement? e) => e is null || string.IsNullOrWhiteSpace(e.Value) ? null : e.Value.Trim();

    private static string NormalizePath(string? group) =>
        group is null ? "" : string.Join('\\', group.Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static void AddFolder(SortedSet<string> folders, string path)
    {
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i <= parts.Length; i++) folders.Add(string.Join('\\', parts.Take(i)));
    }

    /// <summary>„host:port“ bzw. „[v6]:port“ trennen; reine IPv6-Adressen bleiben unverändert.</summary>
    private static (string Host, int? Port) SplitHostPort(string address)
    {
        address = address.Trim();
        if (address.StartsWith('[') && address.IndexOf(']') is var close and > 0)
        {
            var rest = address[(close + 1)..];
            return (address[..(close + 1)], rest.StartsWith(':') && int.TryParse(rest[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var p6) ? p6 : null);
        }
        var colon = address.LastIndexOf(':');
        if (colon > 0 && address.IndexOf(':') == colon
            && int.TryParse(address[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and <= 65535)
            return (address[..colon], p);
        return (address, null);
    }
}
