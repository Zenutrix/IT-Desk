using System.Text.Json;
using System.Text.Json.Serialization;

namespace ITDesk.App.Services;

/// <summary>Lokale App-Einstellungen (keine Zugangsdaten!) unter %APPDATA%/IT-Desk bzw. ~/.config/IT-Desk.</summary>
public sealed class AppSettings
{
    private const int MaxRecent = 8;

    public List<string> RecentFiles { get; set; } = [];

    /// <summary>Datenquelle, die beim Start automatisch geöffnet wird.</summary>
    public string? DefaultSource { get; set; }

    /// <summary>Befehlsleiste: "Standard" (große Symbole, Gruppen) oder "Compact" (schmal, eine Zeile).</summary>
    public string Toolbar { get; set; } = "Standard";

    /// <summary>"System", "Light" oder "Dark".</summary>
    public string Theme { get; set; } = "System";

    /// <summary>Terminal-Darstellung (nur für diesen Benutzer).</summary>
    public TerminalSettings Terminal { get; set; } = new();

    /// <summary>Persönliche Regelsets zur Syntax-Hervorhebung (nur lokal, nicht in der Datenquelle).</summary>
    public List<ITDesk.Core.HighlightSet> PersonalHighlightSets { get; set; } = [];

    /// <summary>Programm-Updates (Kanal, automatische Prüfung).</summary>
    public UpdateSettings Updates { get; set; } = new();

    [JsonIgnore]
    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IT-Desk", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJsonContext.Default.AppSettings) ?? new();
        }
        catch (Exception) { /* defekte Einstellungen ignorieren */ }
        return new();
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
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
