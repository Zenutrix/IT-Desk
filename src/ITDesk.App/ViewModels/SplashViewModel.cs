using CommunityToolkit.Mvvm.ComponentModel;

namespace ITDesk.App.ViewModels;

/// <summary>Schritte beim Programmstart, die das Startfenster anzeigt.</summary>
public enum StartupStep
{
    Settings,
    Connecting,
    Loading,
    Done,
}

/// <summary>Startfenster: Logo, Ladebalken mit echtem Schritt, Version.</summary>
public sealed partial class SplashViewModel : ObservableObject, IProgress<StartupStep>
{
    public string Version { get; } = $"Version {ITDesk.App.Services.UpdateService.Current}";

    [ObservableProperty] public partial string StepText { get; set; } = "Einstellungen laden …";
    [ObservableProperty] public partial double Progress { get; set; } = 0.15;
    [ObservableProperty] public partial bool IsIndeterminate { get; set; }

    /// <summary>Name der Datenquelle für „Verbinde mit …“.</summary>
    public string? SourceName { get; set; }

    public event Action<StartupStep>? StepChanged;

    public void Report(StartupStep value)
    {
        (StepText, Progress, IsIndeterminate) = value switch
        {
            StartupStep.Settings => ("Einstellungen laden …", 0.15, false),
            // Dauer der Datenbankverbindung ist unbekannt: unbestimmter Balken.
            StartupStep.Connecting => (SourceName is { Length: > 0 } n ? $"Verbinde mit {n} …" : "Datenquelle öffnen …", 0.4, true),
            StartupStep.Loading => ("Einträge laden …", 0.8, false),
            _ => ("Fertig", 1.0, false),
        };
        StepChanged?.Invoke(value);
    }
}
