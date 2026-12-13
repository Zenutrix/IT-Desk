using System.Text.Json;
using System.Text.Json.Serialization;

namespace ITDesk.App.Services;

/// <summary>Lokale App-Einstellungen (keine Zugangsdaten!) unter %APPDATA%/IT-Desk bzw. ~/.config/IT-Desk.</summary>
public sealed class AppSettings
{
    private const int MaxRecent = 8;

    /// <summary>Zuletzt geöffnete Datenquellen, die neueste zuerst (die erste wird beim Start geöffnet).</summary>
    public List<string> RecentFiles { get; set; } = [];

    /// <summary>Eingerichtete Datenquellen (Dateipfade bzw. Server-Adressen) für den Umschalter.</summary>
    public List<string> DataSources { get; set; } = [];

    /// <summary>Früher: fest eingestellte Start-Datenquelle. Wird beim Laden in <see cref="DataSources"/> übernommen.</summary>
    public string? DefaultSource { get; set; }

    /// <summary>Befehlsleiste: "Standard" (große Symbole, Gruppen) oder "Compact" (schmal, eine Zeile).</summary>
    public string Toolbar { get; set; } = "Standard";

    /// <summary>"System", "Light" oder "Dark".</summary>
    public string Theme { get; set; } = "System";

    /// <summary>Terminal-Darstellung (nur für diesen Benutzer).</summary>
    public TerminalSettings Terminal { get; set; } = new();

    /// <summary>Persönliche Regelsets zur Syntax-Hervorhebung (nur lokal, nicht in der Datenquelle).</summary>
    public List<ITDesk.Core.HighlightSet> PersonalHighlightSets { get; set; } = [];

    /// <summary>Persönliche Befehlsbausteine für SSH- und Konsolen-Tabs (unverschlüsselt, nur lokal).</summary>
    public List<ITDesk.Core.CommandSnippet> CommandSnippets { get; set; } = [];

    /// <summary>
    /// Zuletzt geprüfter Stand der Protokoll-Kette je Team-Datenbank („seq:hash“). Damit fällt auf, wenn jemand mit
    /// Datenbankrechten frühere Einträge ändert und die Kette neu berechnet. Kein Geheimnis.
    /// </summary>
    public Dictionary<string, string> AuditAnchors { get; set; } = [];

    /// <summary>Aktivierte Plugins: ID → SHA-256 des bestätigten Manifests (ändert sich die Datei, ist das Plugin wieder aus).</summary>
    public Dictionary<string, string> EnabledPlugins { get; set; } = [];

    /// <summary>Selbst gewählter Pfad zu WinBox (wenn es nicht automatisch gefunden wird).</summary>
    public string? WinBoxPath { get; set; }

    /// <summary>Programm-Updates (Kanal, automatische Prüfung).</summary>
    public UpdateSettings Updates { get; set; } = new();

    /// <summary>Optionaler Abgleich mit Bitwarden (Einstellungen → Passwortmanager).</summary>
    public BitwardenSettings Bitwarden { get; set; } = new();

    /// <summary>Begonnene, nicht beendete Einspielvorgänge (nur auf diesem Rechner; siehe <see cref="ITDesk.Core.RestoreJournal"/>).</summary>
    public List<ITDesk.Core.RestoreMark> PendingRestores { get; set; } = [];

    [JsonIgnore]
    public static string FilePath { get; } = Path.Combine(
        DevProfile.Directory(Environment.SpecialFolder.ApplicationData), "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return (JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJsonContext.Default.AppSettings) ?? new()).Migrate();
        }
        catch (Exception) { /* defekte Einstellungen ignorieren */ }
        return new();
    }

    /// <summary>Ältere Einstellungen: bisher verwendete Datenquellen als eingerichtete übernehmen.</summary>
    private AppSettings Migrate()
    {
        if (DataSources.Count == 0)
        {
            if (DefaultSource is { } def) AddSourceCore(def);
            foreach (var p in RecentFiles) AddSourceCore(p);
        }
        DefaultSource = null;
        return this;
    }

    [JsonIgnore]
    public bool IsFirstRun => DataSources.Count == 0 && RecentFiles.Count == 0;

    /// <summary>Datenquelle in die Liste aufnehmen (falls noch nicht drin).</summary>
    public void AddSource(string location)
    {
        if (AddSourceCore(location)) Save();
    }

    private bool AddSourceCore(string location)
    {
        if (DataSources.Any(p => string.Equals(p, location, StringComparison.OrdinalIgnoreCase))) return false;
        DataSources.Add(location);
        return true;
    }

    /// <summary>Datenquelle aus der Liste nehmen (die Datei bzw. Datenbank selbst bleibt unberührt).</summary>
    public void RemoveSource(string location)
    {
        DataSources.RemoveAll(p => string.Equals(p, location, StringComparison.OrdinalIgnoreCase));
        RecentFiles.RemoveAll(p => string.Equals(p, location, StringComparison.OrdinalIgnoreCase));
        Save();
    }

    /// <summary>Datenquelle an gleicher Stelle durch eine geänderte ersetzen (bearbeitete Verbindung, verschobene Datei).</summary>
    public void ReplaceSource(string oldLocation, string newLocation)
    {
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        void Replace(List<string> list)
        {
            var i = list.FindIndex(p => Same(p, oldLocation));
            if (i < 0) return;
            if (!Same(oldLocation, newLocation) && list.Any(p => Same(p, newLocation))) list.RemoveAt(i); // schon vorhanden
            else list[i] = newLocation;
        }
        Replace(DataSources);
        Replace(RecentFiles);
        Save();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, SettingsJsonContext.Default.AppSettings));
        }
        catch (Exception) { /* Einstellungen sind nicht kritisch */ }
    }

    public void AddRecent(string path)
    {
        RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > MaxRecent) RecentFiles.RemoveRange(MaxRecent, RecentFiles.Count - MaxRecent);
        Save();
    }
}

/// <summary>Schrift, Größe und Farbschema des Terminals.</summary>
public sealed class TerminalSettings
{
    public string FontFamily { get; set; } = "Cascadia Mono";
    public double FontSize { get; set; } = 14;
    /// <summary>Schlüssel aus <c>TerminalThemes</c>.</summary>
    public string Theme { get; set; } = "itdesk";
    /// <summary>Hervorhebung für diesen Benutzer überhaupt anwenden.</summary>
    public bool HighlightEnabled { get; set; } = true;
    public string CursorStyle { get; set; } = "Block";
    public bool CursorBlink { get; set; } = true;
    public int Scrollback { get; set; } = 5000;
    /// <summary>Markierter Text wird automatisch kopiert, Rechtsklick fügt ein (wie PuTTY).</summary>
    public bool CopyOnSelect { get; set; }
    /// <summary>Glocke (BEL): „Off“, „Visual“, „Sound“ oder „Both“.</summary>
    public string Bell { get; set; } = "Visual";

    public ITDesk.Core.TerminalProfile ToProfile() => new()
    {
        FontFamily = FontFamily, FontSize = FontSize, Theme = Theme, CursorStyle = CursorStyle,
        CursorBlink = CursorBlink, Scrollback = Scrollback, Bell = Bell,
    };

    /// <summary>Globale Einstellungen mit der Abweichung einer Sitzung überlagern.</summary>
    public TerminalSettings WithOverride(ITDesk.Core.TerminalProfile? over)
    {
        var m = ITDesk.Core.TerminalProfile.Merge(ToProfile(), over);
        return new TerminalSettings
        {
            FontFamily = m.FontFamily!, FontSize = m.FontSize!.Value, Theme = m.Theme!, CursorStyle = m.CursorStyle!,
            CursorBlink = m.CursorBlink!.Value, Scrollback = m.Scrollback!.Value, Bell = m.Bell!,
            HighlightEnabled = HighlightEnabled, CopyOnSelect = CopyOnSelect,
        };
    }

    public ITDesk.Terminal.CursorShape CursorShape => CursorStyle switch
    {
        "Underline" => ITDesk.Terminal.CursorShape.Underline,
        "Bar" => ITDesk.Terminal.CursorShape.Bar,
        _ => ITDesk.Terminal.CursorShape.Block,
    };

    public ITDesk.Terminal.TerminalBellMode BellMode =>
        Enum.TryParse<ITDesk.Terminal.TerminalBellMode>(Bell, true, out var b) ? b : ITDesk.Terminal.TerminalBellMode.Visual;
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
