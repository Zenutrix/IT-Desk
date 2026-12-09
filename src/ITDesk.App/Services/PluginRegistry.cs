using ITDesk.Protocols.Remote.Plugins;

namespace ITDesk.App.Services;

/// <summary>
/// Installierte Manifest-Plugins (Ordner „plugins“ neben den Einstellungen). Benutzbar ist ein Plugin nur, wenn der Benutzer es
/// aktiviert hat und sich die Datei seitdem nicht geändert hat (SHA-256 in den Einstellungen).
/// </summary>
public sealed class PluginRegistry
{
    private readonly AppSettings _settings;

    public PluginRegistry(AppSettings settings)
    {
        _settings = settings;
        Reload();
    }

    public static string Directory { get; } = Path.Combine(DevProfile.Directory(Environment.SpecialFolder.ApplicationData), "plugins");

    public IReadOnlyList<PluginDefinition> All { get; private set; } = [];

    public void Reload()
    {
        try { All = PluginCatalog.Load(Directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { All = []; }
    }

    public bool IsEnabled(PluginDefinition p) =>
        p.IsValid && _settings.EnabledPlugins.TryGetValue(p.Manifest!.Id, out var sha) && sha == p.Sha256Hex;

    /// <summary>Aktiviert, aber die Datei wurde seitdem geändert – muss neu bestätigt werden.</summary>
    public bool IsChanged(PluginDefinition p) =>
        p.IsValid && _settings.EnabledPlugins.TryGetValue(p.Manifest!.Id, out var sha) && sha != p.Sha256Hex;

    public IEnumerable<PluginDefinition> Enabled => All.Where(IsEnabled);

    /// <summary>Aktiviertes Plugin mit dieser ID, sonst null.</summary>
    public PluginDefinition? Find(string? id) => id is null ? null : All.FirstOrDefault(p => p.IsValid && p.Manifest!.Id == id && IsEnabled(p));

    /// <summary>Installiert, aber (noch) nicht benutzbar – für eine verständliche Meldung.</summary>
    public PluginDefinition? FindAny(string? id) => id is null ? null : All.FirstOrDefault(p => p.IsValid && p.Manifest!.Id == id);

    public void SetEnabled(PluginDefinition p, bool enabled)
    {
        if (!p.IsValid) return;
        if (enabled) _settings.EnabledPlugins[p.Manifest!.Id] = p.Sha256Hex;
        else _settings.EnabledPlugins.Remove(p.Manifest!.Id);
        _settings.Save();
    }
}
