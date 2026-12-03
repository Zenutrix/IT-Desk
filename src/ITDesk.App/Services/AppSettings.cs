using System.Text.Json;
using System.Text.Json.Serialization;

namespace ITDesk.App.Services;

/// <summary>Lokale App-Einstellungen (keine Zugangsdaten!) unter %APPDATA%/IT-Desk bzw. ~/.config/IT-Desk.</summary>
public sealed class AppSettings
{
    private const int MaxRecent = 8;

    public List<string> RecentFiles { get; set; } = [];

    /// <summary>"System", "Light" oder "Dark".</summary>
    public string Theme { get; set; } = "System";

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

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
