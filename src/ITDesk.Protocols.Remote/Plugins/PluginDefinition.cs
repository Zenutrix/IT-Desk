using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ITDesk.Core;

namespace ITDesk.Protocols.Remote.Plugins;

/// <summary>Betriebssystem, für das ein Plugin-Aufruf gebaut wird.</summary>
public enum PluginPlatform { Windows, Linux, MacOS }

/// <summary>Art eines Plugin-Felds. Host, Port, Benutzer, Domäne und Passwort landen in den normalen Eintragsfeldern.</summary>
public enum PluginFieldKind { Host, Port, Username, Domain, Password, Text, Url }

/// <summary>Wie das Passwort an das Programm kommt – nie über die Befehlszeile.</summary>
public enum PluginPasswordMode { None, Environment, Clipboard }

public sealed record PluginField(string Key, string Label, PluginFieldKind Kind, bool Required, string? Default, string? Hint);

public sealed record PluginLaunch(string Program, IReadOnlyList<string> Arguments);

public sealed record PluginManifest(
    string Id,
    string Name,
    string Version,
    string Author,
    string Description,
    string Category,
    string? Homepage,
    bool Console,
    IReadOnlyList<PluginField> Fields,
    IReadOnlyDictionary<PluginPlatform, PluginLaunch> Launch,
    PluginPasswordMode PasswordMode,
    string? PasswordVariable);

/// <summary>
/// Plugin, Stufe 1: ein JSON-Manifest beschreibt einen Sitzungstyp – Felder, Programm und Argumentvorlage. Kein eigener Code.
/// „Sicherheit zuerst“:
/// <list type="bullet">
/// <item>Das Manifest wird beim Laden streng geprüft; Fehler machen es unbrauchbar (nichts wird „repariert“).</item>
/// <item>Aufruf ohne Shell: Programm fest im Manifest, Argumente einzeln, Platzhalter nur für deklarierte Felder.</item>
/// <item>Keine Shells und Skript-Interpreter als Programm (sonst würden Feldwerte als Befehl gelesen).</item>
/// <item>Das Passwort nie in der Befehlszeile – nur als Umgebungsvariable des Kindprozesses oder über die Zwischenablage.</item>
/// <item>Feldwerte werden geprüft (Host, Benutzer, keine Steuerzeichen, kein führendes „-“).</item>
/// <item>Aktiviert wird ein Plugin vom Benutzer mit seinem SHA-256 – ändert sich die Datei, ist es wieder aus.</item>
/// </list>
/// </summary>
public sealed partial class PluginDefinition
{
    public const int SchemaVersion = 1;
    public const int MaxManifestBytes = 64 * 1024;
    private const int MaxFields = 16;
    private const int MaxArguments = 32;

    /// <summary>Option am Eintrag: ID des Plugins.</summary>
    public const string IdOption = "plugin.id";

    /// <summary>Option am Eintrag für ein Text-/URL-Feld des Plugins.</summary>
    public static string FieldOption(string key) => $"plugin.f.{key}";

    // Programme, die ihre Argumente selbst als Befehl/Skript auswerten: als Plugin-Programm verboten.
    private static readonly HashSet<string> Interpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "command", "powershell", "pwsh", "wscript", "cscript", "mshta", "rundll32", "regsvr32", "msiexec", "wsl", "bash", "sh", "zsh",
        "dash", "ksh", "csh", "tcsh", "fish", "env", "sudo", "doas", "su", "xargs", "python", "python3", "py", "node", "deno", "bun", "perl",
        "ruby", "php", "lua", "osascript", "open", "xdg-open", "start", "explorer", "java", "javaw", "dotnet", "conhost", "schtasks", "at",
    };
    private static readonly HashSet<string> ScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".sh", ".py", ".pl", ".rb", ".command", ".scpt", ".lnk", ".url",
    };

    private PluginDefinition(string source, string sha) { Source = source; Sha256Hex = sha; }

    /// <summary>Herkunft (Ordnername) – für Meldungen.</summary>
    public string Source { get; }

    /// <summary>SHA-256 des Manifests in Kleinbuchstaben-Hex; daran hängt die Freigabe.</summary>
    public string Sha256Hex { get; }

    public PluginManifest? Manifest { get; private set; }
    public List<string> Errors { get; } = [];
    public bool IsValid => Manifest is not null && Errors.Count == 0;

    public static PluginDefinition Parse(string json, string source) => Parse(Encoding.UTF8.GetBytes(json), source);

    public static PluginDefinition Parse(byte[] bytes, string source)
    {
        var def = new PluginDefinition(source, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        if (bytes.Length > MaxManifestBytes) { def.Errors.Add($"Manifest ist zu groß (höchstens {MaxManifestBytes / 1024} KB)."); return def; }
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8, CommentHandling = JsonCommentHandling.Skip });
            def.Manifest = def.Read(doc.RootElement);
        }
        catch (JsonException) { def.Errors.Add("Manifest ist kein gültiges JSON."); }
        if (def.Errors.Count > 0) def.Manifest = null;
        return def;
    }

    // ---- Prüfen beim Laden --------------------------------------------------------------

    private PluginManifest? Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) { Errors.Add("Manifest muss ein JSON-Objekt sein."); return null; }
        if (!root.TryGetProperty("schema", out var schema) || !schema.TryGetInt32(out var sv) || sv != SchemaVersion)
        {
            Errors.Add($"„schema“ muss {SchemaVersion} sein (diese IT-Desk-Version kennt nur Stufe 1).");
            return null;
        }
        var id = Str(root, "id", 64, required: true);
        if (id is not null && !IdRegex().IsMatch(id)) Errors.Add("„id“: nur Kleinbuchstaben, Ziffern, Punkt und Bindestrich, 3–64 Zeichen (z. B. „autor.programm“).");
        var name = Str(root, "name", 60, required: true);
        var version = Str(root, "version", 32, required: true);
        var author = Str(root, "author", 80, required: true);
        var description = Str(root, "description", 300) ?? "";
        var category = Str(root, "category", 40) ?? "Plugins";
        var homepage = Str(root, "homepage", 200);
        if (homepage is not null && !homepage.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) Errors.Add("„homepage“ muss mit https:// beginnen.");
        var console = root.TryGetProperty("console", out var c) && c.ValueKind == JsonValueKind.True;

        var fields = ReadFields(root);
        var keys = fields.ToDictionary(f => f.Key, StringComparer.Ordinal);

        var launch = new Dictionary<PluginPlatform, PluginLaunch>();
        var mode = PluginPasswordMode.None;
        string? variable = null;
        if (!root.TryGetProperty("launch", out var l) || l.ValueKind != JsonValueKind.Object) Errors.Add("„launch“ fehlt.");
        else
        {
            foreach (var (prop, platform) in new[] { ("windows", PluginPlatform.Windows), ("linux", PluginPlatform.Linux), ("macos", PluginPlatform.MacOS) })
                if (l.TryGetProperty(prop, out var p)) { if (ReadLaunch(p, prop, keys) is { } pl) launch[platform] = pl; }
            if (launch.Count == 0 && Errors.Count == 0) Errors.Add("„launch“ braucht mindestens „windows“, „linux“ oder „macos“.");
            (mode, variable) = ReadPassword(l);
        }
        if (mode == PluginPasswordMode.None && fields.Any(f => f.Kind == PluginFieldKind.Password))
            Errors.Add("Ein Passwortfeld braucht „launch.password“ („env:NAME“ oder „clipboard“).");

        return Errors.Count > 0 ? null
            : new PluginManifest(id!, name!, version!, author!, description, category, homepage, console, fields, launch, mode, variable);
    }

    private List<PluginField> ReadFields(JsonElement root)
    {
        var list = new List<PluginField>();
        if (!root.TryGetProperty("fields", out var arr)) return list;
        if (arr.ValueKind != JsonValueKind.Array) { Errors.Add("„fields“ muss eine Liste sein."); return list; }
        if (arr.GetArrayLength() > MaxFields) { Errors.Add($"Höchstens {MaxFields} Felder."); return list; }
        var kinds = new HashSet<PluginFieldKind>();
        foreach (var f in arr.EnumerateArray())
        {
            if (f.ValueKind != JsonValueKind.Object) { Errors.Add("Jedes Feld muss ein Objekt sein."); continue; }
            var key = Str(f, "key", 32, required: true, ctx: "Feld");
            var label = Str(f, "label", 40, required: true, ctx: "Feld");
            var kindText = Str(f, "kind", 20, required: true, ctx: "Feld");
            if (key is null || label is null || kindText is null) continue;
            if (!KeyRegex().IsMatch(key)) { Errors.Add($"Feld „{key}“: Schlüssel nur aus Kleinbuchstaben, Ziffern und „_“."); continue; }
            if (!Enum.TryParse<PluginFieldKind>(kindText, true, out var kind) || int.TryParse(kindText, out _))
            {
                Errors.Add($"Feld „{key}“: unbekannte Art „{kindText}“ (erlaubt: host, port, username, domain, password, text, url).");
                continue;
            }
            if (kind is not (PluginFieldKind.Text or PluginFieldKind.Url) && !kinds.Add(kind)) { Errors.Add($"Feld „{key}“: Art „{kindText}“ gibt es doppelt."); continue; }
            if (list.Any(x => x.Key == key)) { Errors.Add($"Feld „{key}“ gibt es doppelt."); continue; }
            var required = f.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.True;
            var def = Str(f, "default", 200, ctx: $"Feld „{key}“");
            if (kind == PluginFieldKind.Password && def is not null) { Errors.Add($"Feld „{key}“: ein Passwort darf keinen Vorgabewert haben."); continue; }
            if (kind == PluginFieldKind.Port && def is not null && !(int.TryParse(def, out var dp) && dp is > 0 and <= 65535))
            { Errors.Add($"Feld „{key}“: Vorgabe ist kein gültiger Port."); continue; }
            list.Add(new PluginField(key, label, kind, required, def, Str(f, "hint", 120, ctx: $"Feld „{key}“")));
        }
        return list;
    }

    private PluginLaunch? ReadLaunch(JsonElement p, string name, Dictionary<string, PluginField> fields)
    {
        if (p.ValueKind != JsonValueKind.Object) { Errors.Add($"„launch.{name}“ muss ein Objekt sein."); return null; }
        var program = Str(p, "program", 260, required: true, ctx: $"launch.{name}");
        if (program is null) return null;
        if (program.Contains('{') || program.Contains('}')) { Errors.Add($"launch.{name}: Das Programm darf keine Platzhalter enthalten."); return null; }
        if (program.Any(char.IsControl) || program.Contains('"') || program.StartsWith('-')) { Errors.Add($"launch.{name}: Programmpfad ist ungültig."); return null; }
        var file = Path.GetFileName(program.Replace('\\', '/').Split('/')[^1]);
        if (Interpreters.Contains(Path.GetFileNameWithoutExtension(file)) || ScriptExtensions.Contains(Path.GetExtension(file)))
        {
            Errors.Add($"launch.{name}: „{file}“ ist eine Shell oder ein Skript – nicht erlaubt, weil Feldwerte dort als Befehl gelesen würden.");
            return null;
        }

        var args = new List<string>();
        if (p.TryGetProperty("args", out var a))
        {
            if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() > MaxArguments) { Errors.Add($"launch.{name}: „args“ muss eine Liste mit höchstens {MaxArguments} Einträgen sein."); return null; }
            foreach (var arg in a.EnumerateArray())
            {
                if (arg.ValueKind != JsonValueKind.String || arg.GetString() is not { Length: <= 1000 } s || s.Any(char.IsControl))
                { Errors.Add($"launch.{name}: Jedes Argument muss ein Text ohne Steuerzeichen sein."); return null; }
                foreach (Match m in PlaceholderRegex().Matches(s))
                {
                    var key = m.Groups[1].Value;
                    if (!fields.TryGetValue(key, out var field)) { Errors.Add($"launch.{name}: Platzhalter „{{{key}}}“ ist kein Feld des Plugins."); return null; }
                    if (field.Kind == PluginFieldKind.Password) { Errors.Add($"launch.{name}: Das Passwort darf nie in der Befehlszeile stehen (Platzhalter „{{{key}}}“)."); return null; }
                }
                if (PlaceholderRegex().Replace(s, "").IndexOfAny(['{', '}']) >= 0) { Errors.Add($"launch.{name}: Ungültige geschweifte Klammer in „{s}“."); return null; }
                args.Add(s);
            }
        }
        return new PluginLaunch(program, args);
    }

    private (PluginPasswordMode, string?) ReadPassword(JsonElement launch)
    {
        var text = Str(launch, "password", 70, ctx: "launch");
        if (text is null or "none") return (PluginPasswordMode.None, null);
        if (text == "clipboard") return (PluginPasswordMode.Clipboard, null);
        if (text.StartsWith("env:", StringComparison.Ordinal))
        {
            var v = text[4..];
            // Nur Variablen, die erkennbar ein Geheimnis tragen – sonst ließe sich z. B. PATH oder LD_PRELOAD umlenken.
            if (EnvRegex().IsMatch(v) && (v.Contains("PASS", StringComparison.Ordinal) || v.Contains("PWD", StringComparison.Ordinal)
                || v.Contains("SECRET", StringComparison.Ordinal) || v.Contains("TOKEN", StringComparison.Ordinal))
                && !v.StartsWith("LD_", StringComparison.Ordinal) && !v.StartsWith("DYLD_", StringComparison.Ordinal) && v is not ("PWD" or "OLDPWD"))
                return (PluginPasswordMode.Environment, v);
            Errors.Add("„launch.password“: Variablenname muss aus Großbuchstaben, Ziffern und „_“ bestehen und PASS, PWD, SECRET oder TOKEN enthalten.");
            return (PluginPasswordMode.None, null);
        }
        Errors.Add("„launch.password“ muss „env:NAME“, „clipboard“ oder „none“ sein.");
        return (PluginPasswordMode.None, null);
    }

    private string? Str(JsonElement o, string name, int max, bool required = false, string? ctx = null)
    {
        var where = ctx is null ? $"„{name}“" : $"{ctx}: „{name}“";
        if (!o.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            if (required) Errors.Add($"{where} fehlt.");
            return null;
        }
        if (v.ValueKind != JsonValueKind.String) { Errors.Add($"{where} muss ein Text sein."); return null; }
        var s = v.GetString()!.Trim();
        if (s.Length == 0) { if (required) Errors.Add($"{where} ist leer."); return null; }
        if (s.Length > max || s.Any(char.IsControl)) { Errors.Add($"{where} ist zu lang oder enthält Steuerzeichen."); return null; }
        return s;
    }

    // ---- Aufruf bauen --------------------------------------------------------------------

    public static PluginPlatform CurrentPlatform =>
        OperatingSystem.IsWindows() ? PluginPlatform.Windows : OperatingSystem.IsMacOS() ? PluginPlatform.MacOS : PluginPlatform.Linux;

    /// <summary>Gibt es einen Aufruf für dieses Betriebssystem?</summary>
    public bool Supports(PluginPlatform platform) => Manifest?.Launch.ContainsKey(platform) == true;

    /// <summary>Wert eines Felds am Eintrag (Passwort ausgenommen).</summary>
    public static string? FieldValue(PluginField f, Entry e) => f.Kind switch
    {
        PluginFieldKind.Host => e.Host,
        PluginFieldKind.Port => e.Port?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        PluginFieldKind.Username => e.Username,
        PluginFieldKind.Domain => e.Domain,
        PluginFieldKind.Password => null,
        _ => e.Get(FieldOption(f.Key)),
    } is { Length: > 0 } v ? v : f.Default;

    /// <summary>
    /// Programmaufruf für einen Eintrag bauen. Null mit <paramref name="error"/>, wenn ein Pflichtfeld fehlt oder ein Wert unsicher ist.
    /// Argumente, deren Platzhalter leer bleiben, entfallen ganz (z. B. „/path={path}“ ohne Pfad).
    /// </summary>
    public CommandSpec? BuildCommand(Entry entry, string? password, PluginPlatform platform, out string? error)
    {
        error = null;
        if (Manifest is not { } m) { error = "Das Plugin ist ungültig."; return null; }
        if (!m.Launch.TryGetValue(platform, out var launch)) { error = $"„{m.Name}“ gibt es nicht für dieses Betriebssystem."; return null; }

        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var f in m.Fields)
        {
            if (f.Kind == PluginFieldKind.Password) continue;
            var v = FieldValue(f, entry);
            if (v is null) { if (f.Required) { error = $"Pflichtfeld „{f.Label}“ fehlt."; return null; } }
            else if (!IsSafeValue(f, v)) { error = $"„{f.Label}“ enthält unzulässige Zeichen."; return null; }
            values[f.Key] = v;
        }
        if (m.Fields.Any(f => f.Kind == PluginFieldKind.Password && f.Required) && string.IsNullOrEmpty(password))
        { error = "Für dieses Plugin ist ein Passwort nötig."; return null; }

        var args = new List<string>();
        foreach (var template in launch.Arguments)
        {
            var missing = false;
            var arg = PlaceholderRegex().Replace(template, mt =>
            {
                var v = values.GetValueOrDefault(mt.Groups[1].Value);
                if (v is null) missing = true;
                return v ?? "";
            });
            if (missing) continue;
            // Ein Wert am Anfang eines Arguments darf keine Option werden.
            if (arg.StartsWith('-') && !template.StartsWith('-')) { error = "Ein Feldwert darf nicht mit „-“ beginnen."; return null; }
            args.Add(arg);
        }

        var spec = new CommandSpec(ExpandProgram(launch.Program), args, m.Console, $"Plugin {m.Name}");
        if (!string.IsNullOrEmpty(password))
        {
            if (m.PasswordMode == PluginPasswordMode.Environment) spec = spec with { Environment = new Dictionary<string, string> { [m.PasswordVariable!] = password } };
            else if (m.PasswordMode == PluginPasswordMode.Clipboard) spec = spec with { CopyPassword = true };
        }
        return spec;
    }

    private static bool IsSafeValue(PluginField f, string v) => f.Kind switch
    {
        PluginFieldKind.Host => LaunchGuard.IsSafeHost(v),
        PluginFieldKind.Port => int.TryParse(v, out var p) && p is > 0 and <= 65535,
        PluginFieldKind.Username => LaunchGuard.IsSafeUser(v),
        PluginFieldKind.Url => Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && !v.Any(char.IsControl),
        _ => v.Length <= 1000 && !v.Any(char.IsControl),
    };

    /// <summary>Bekannte Ordner am Anfang des Programmpfads einsetzen (%ProgramFiles%, ~/ …), sonst unverändert.</summary>
    private static string ExpandProgram(string program)
    {
        foreach (var (token, folder) in new[]
        {
            ("%ProgramFiles%", Environment.SpecialFolder.ProgramFiles), ("%ProgramFiles(x86)%", Environment.SpecialFolder.ProgramFilesX86),
            ("%LocalAppData%", Environment.SpecialFolder.LocalApplicationData), ("%AppData%", Environment.SpecialFolder.ApplicationData),
        })
            if (program.StartsWith(token, StringComparison.OrdinalIgnoreCase)) return Environment.GetFolderPath(folder) + program[token.Length..];
        if (program.StartsWith("~/", StringComparison.Ordinal)) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), program[2..]);
        return program;
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9.-]{2,63}\z")]
    private static partial Regex IdRegex();

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,31}\z")]
    private static partial Regex KeyRegex();

    [GeneratedRegex(@"\A[A-Z][A-Z0-9_]{1,63}\z")]
    private static partial Regex EnvRegex();

    [GeneratedRegex(@"\{([a-z][a-z0-9_]{0,31})\}")]
    private static partial Regex PlaceholderRegex();
}

/// <summary>Plugins aus einem Ordner lesen: je Unterordner eine <c>plugin.json</c>. Defekte Manifeste kommen mit Fehlern zurück.</summary>
public static class PluginCatalog
{
    public static List<PluginDefinition> Load(string directory)
    {
        var list = new List<PluginDefinition>();
        if (!Directory.Exists(directory)) return list;
        foreach (var dir in Directory.EnumerateDirectories(directory).Order(StringComparer.OrdinalIgnoreCase))
        {
            var file = Path.Combine(dir, "plugin.json");
            if (!File.Exists(file)) continue;
            var source = Path.GetFileName(dir);
            try
            {
                var info = new FileInfo(file);
                list.Add(info.Length > PluginDefinition.MaxManifestBytes
                    ? PluginDefinition.Parse(new byte[PluginDefinition.MaxManifestBytes + 1], source)
                    : PluginDefinition.Parse(File.ReadAllBytes(file), source));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var broken = PluginDefinition.Parse("null", source);
                broken.Errors.Clear();
                broken.Errors.Add($"Datei nicht lesbar: {ex.Message}");
                list.Add(broken);
            }
        }
        // Doppelte IDs: nur die erste gilt.
        foreach (var dup in list.Where(p => p.IsValid).GroupBy(p => p.Manifest!.Id).SelectMany(g => g.Skip(1)).ToList())
            dup.Errors.Add($"ID „{dup.Manifest!.Id}“ gibt es schon in einem anderen Ordner.");
        return list;
    }
}
