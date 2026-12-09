using System.Diagnostics;
using Avalonia.Threading;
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

/// <summary>
/// Startfenster: Logo, Ladebalken, Version. Der Balken springt nicht von Schritt zu Schritt, sondern läuft flüssig:
/// Er strebt dem Ziel des aktuellen Schritts zu, wartet auf langsame Schritte mit kleiner werdendem Tempo und füllt sich
/// höchstens so schnell, wie die Mindestanzeigedauer verstreicht – so läuft er beim schnellen Start gleichmäßig voll.
/// </summary>
public sealed partial class SplashViewModel : ObservableObject, IProgress<StartupStep>
{
    /// <summary>So lange ist das Startfenster mindestens zu sehen (App.axaml.cs wartet darauf).</summary>
    public static readonly TimeSpan MinimumDuration = TimeSpan.FromMilliseconds(2500);

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _timer;
    private TimeSpan _stepStarted;
    private double _stepFrom;
    private double _stepTo = 0.3;
    private bool _creeping; // Dauer unbekannt (Verbindung): langsam weiter, nie ganz ans Ziel
    private TaskCompletionSource? _full;

    public SplashViewModel()
    {
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) => Tick());
        _timer.Start();
    }

    public string Version { get; } = $"Version {ITDesk.App.Services.UpdateService.Current}";

    [ObservableProperty] public partial string StepText { get; set; } = "Einstellungen laden …";

    /// <summary>Angezeigter Fortschritt (0–1), wird laufend nachgeführt.</summary>
    [ObservableProperty] public partial double Progress { get; set; }

    /// <summary>Name der Datenquelle für „Verbinde mit …“.</summary>
    public string? SourceName { get; set; }

    /// <summary>Endet, wenn das Startfenster lange genug zu sehen war. Dialoge beim Start warten darauf,
    /// sonst verschwindet das Startfenster (z. B. vor dem Einrichtungsassistenten) schon, bevor es erscheint.</summary>
    public Task MinimumShown { get; set; } = Task.CompletedTask;

    public event Action<StartupStep>? StepChanged;

    public void Report(StartupStep value)
    {
        string text;
        (text, _stepTo, _creeping) = value switch
        {
            StartupStep.Settings => ("Einstellungen laden …", 0.3, false),
            StartupStep.Connecting => (SourceName is { Length: > 0 } n ? $"Verbinde mit {n} …" : "Datenquelle öffnen …", 0.85, true),
            StartupStep.Loading => ("Einträge laden …", 0.95, false),
            _ => ("Fertig", 1.0, false),
        };
        StepText = text;
        _stepFrom = Progress;
        _stepStarted = _clock.Elapsed;
        StepChanged?.Invoke(value);
    }

    /// <summary>Wartet, bis der Balken sichtbar voll ist (höchstens kurz), damit er nicht bei 90 % verschwindet.</summary>
    public Task WaitUntilFullAsync()
    {
        if (Progress >= 0.999) return Task.CompletedTask;
        _full ??= new TaskCompletionSource();
        return Task.WhenAny(_full.Task, Task.Delay(600));
    }

    /// <summary>Animation beenden (Startfenster geschlossen).</summary>
    public void Stop() => _timer.Stop();

    private void Tick()
    {
        var now = _clock.Elapsed;
        var target = _stepTo;
        if (_creeping)
        {
            // Unbekannte Dauer: in Richtung Ziel, aber immer langsamer (nach 4 s etwa zwei Drittel des Wegs).
            var t = (now - _stepStarted).TotalSeconds;
            target = _stepFrom + (_stepTo - _stepFrom) * (1 - Math.Exp(-t / 4));
        }
        // Nicht schneller als die Mindestanzeigedauer: beim schnellen Start gleichmäßig von 0 bis 100 %.
        var byTime = Math.Clamp(now / MinimumDuration, 0, 1);
        target = Math.Min(target, EaseOut(byTime));

        // Weich nachführen statt springen.
        var next = Progress + (target - Progress) * 0.18;
        if (target - next < 0.002) next = target;
        if (Math.Abs(next - Progress) > 0.0005 || next == target) Progress = next;

        if (Progress >= 0.999 && _full is { } full)
        {
            _full = null;
            full.TrySetResult();
        }
    }

    private static double EaseOut(double x) => 1 - Math.Pow(1 - x, 2);
}
