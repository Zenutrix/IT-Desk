namespace ITDesk.App.Services;

/// <summary>Dinge, die das ViewModel vom Fenster braucht (Dateidialoge, Zwischenablage, Fokus).</summary>
public interface IUiHost
{
    Task<string?> PickOpenFileAsync();
    Task<string?> PickSaveFileAsync(string suggestedName);

    /// <summary>Beliebige Datei auswählen (z. B. privaten SSH-Schlüssel).</summary>
    Task<string?> PickAnyFileAsync(string title);

    /// <summary>Speicherort für eine heruntergeladene Datei (beliebiger Typ).</summary>
    Task<string?> PickDownloadTargetAsync(string suggestedName);

    /// <summary>Mehrere Dateien auswählen (z. B. zum Hochladen).</summary>
    Task<IReadOnlyList<string>> PickFilesAsync(string title);
    Task SetClipboardTextAsync(string? text);
    Task<string?> GetClipboardTextAsync();
    void FocusSearch();
}
