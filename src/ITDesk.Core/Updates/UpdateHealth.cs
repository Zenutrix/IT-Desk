using System.Text.Json;
using System.Text.Json.Serialization;

namespace ITDesk.Core.Updates;

/// <summary>
/// Rückfall nach einem Update (siehe docs/UPDATES.md): Vor dem Installieren merkt sich IT-Desk die bisherige Version samt
/// ihrem geprüften Vollpaket. Startet die neue Version mehrmals hintereinander nicht sauber (Absturz vor dem ersten stabilen
/// Lauf), wird beim nächsten Start auf die bisherige Version zurückgesetzt und die fehlerhafte Version übersprungen.
/// </summary>
public sealed class UpdateHealth
{
    /// <summary>So viele Starts ohne stabilen Lauf werden toleriert; beim nächsten wird zurückgerollt.</summary>
    public const int MaxFailedStarts = 2;

    /// <summary>Version, die gerade installiert wurde und sich noch bewähren muss.</summary>
    public string? Pending { get; set; }

    /// <summary>Version vor dem Update (Ziel eines Rückfalls).</summary>
    public string? Previous { get; set; }

    /// <summary>Dateiname des Vollpakets der vorherigen Version im Rückfall-Ordner.</summary>
    public string? PreviousPackage { get; set; }

    /// <summary>Starts der neuen Version ohne stabilen Lauf.</summary>
    public int Starts { get; set; }

    /// <summary>Diese Version nicht erneut anbieten (wurde zurückgerollt oder ließ sich nicht installieren).</summary>
    public string? Skipped { get; set; }

    public enum StartupAction { None, RollBack }

    /// <summary>Vor dem Installieren: Rückfall-Informationen festhalten.</summary>
    public void BeginUpdate(AppVersion current, AppVersion target, string? previousPackage)
    {
        Pending = target.ToString();
        Previous = current.ToString();
        PreviousPackage = previousPackage;
        Starts = 0;
    }

    /// <summary>Bei jedem Programmstart aufrufen (vor dem Fenster).</summary>
    public StartupAction OnStartup(AppVersion running)
    {
        if (!AppVersion.TryParse(Pending, out var pending)) return StartupAction.None;

        if (running == pending)
        {
            Starts++;
            return Starts > MaxFailedStarts && PreviousPackage is not null && AppVersion.TryParse(Previous, out var prev) && prev < running
                ? StartupAction.RollBack
                : StartupAction.None;
        }

        // Neue Version läuft nicht: Installation fehlgeschlagen oder bereits zurückgerollt → nicht erneut anbieten.
        if (running < pending) Skipped = Pending;
        Clear();
        return StartupAction.None;
    }

    /// <summary>Rückfall wird ausgeführt: fehlerhafte Version überspringen.</summary>
    public void OnRollBack()
    {
        Skipped = Pending;
        Clear();
    }

    /// <summary>Die laufende Version hat sich bewährt (Fenster stabil offen oder sauber beendet).</summary>
    public bool MarkHealthy(AppVersion running)
    {
        if (!AppVersion.TryParse(Pending, out var pending) || running != pending) return false;
        Clear();
        return true;
    }

    /// <summary>Ein Release dieser Version soll nicht angeboten werden.</summary>
    public bool IsSkipped(AppVersion version) => AppVersion.TryParse(Skipped, out var s) && s == version;

    private void Clear()
    {
        Pending = Previous = PreviousPackage = null;
        Starts = 0;
    }

    public static UpdateHealth Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize(File.ReadAllText(path), UpdateHealthJsonContext.Default.UpdateHealth) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Defekter Zustand: kein Rückfall, normal weiter.
        }
        return new();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, UpdateHealthJsonContext.Default.UpdateHealth));
        File.Move(tmp, path, overwrite: true);
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(UpdateHealth))]
internal sealed partial class UpdateHealthJsonContext : JsonSerializerContext;
