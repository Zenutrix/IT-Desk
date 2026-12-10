namespace ITDesk.App.Services;

/// <summary>Dinge, die das ViewModel vom Fenster braucht (Dateidialoge, Zwischenablage, Fokus).</summary>
public interface IUiHost
{
    /// <summary>Tab in einem eigenen Fenster zeigen (abdocken).</summary>
    void ShowDetachedTab(ITDesk.App.ViewModels.TabViewModel tab, Avalonia.PixelPoint? screenPosition);

    /// <summary>Eigenes Fenster eines Tabs schließen, ohne die Sitzung zu beenden.</summary>
    void CloseDetachedTab(ITDesk.App.ViewModels.TabViewModel tab);

    Task<string?> PickOpenFileAsync();
    Task<string?> PickSaveFileAsync(string suggestedName);

    /// <summary>Beliebige Datei auswählen (z. B. privaten SSH-Schlüssel).</summary>
    Task<string?> PickAnyFileAsync(string title);

    /// <summary>Speicherort für eine heruntergeladene Datei (beliebiger Typ).</summary>
    Task<string?> PickDownloadTargetAsync(string suggestedName);

    /// <summary>Datei zum Importieren auswählen (Filter: Name und Muster, z. B. „*.rdm“).</summary>
    Task<string?> PickImportFileAsync(string title, string filterName, IReadOnlyList<string> patterns) => PickAnyFileAsync(title);

    /// <summary>Lokalen Ordner auswählen (z. B. als Ziel für einen Ordner-Download); null = abgebrochen.</summary>
    Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);

    /// <summary>Mehrere Dateien auswählen (z. B. zum Hochladen).</summary>
    Task<IReadOnlyList<string>> PickFilesAsync(string title);
    Task SetClipboardTextAsync(string? text);
    Task<string?> GetClipboardTextAsync();
    void FocusSearch();
}
