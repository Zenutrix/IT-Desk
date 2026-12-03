namespace ITDesk.App.Services;

/// <summary>Dinge, die das ViewModel vom Fenster braucht (Dateidialoge, Zwischenablage, Fokus).</summary>
public interface IUiHost
{
    Task<string?> PickOpenFileAsync();
    Task<string?> PickSaveFileAsync(string suggestedName);
    Task SetClipboardTextAsync(string? text);
    Task<string?> GetClipboardTextAsync();
    void FocusSearch();
}
