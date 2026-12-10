using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Controls;
using ITDesk.App.Services;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

/// <summary>
/// Tab mit dem Fenster eines externen Programms (derzeit WinBox, nur Windows). Das Programm läuft als eigener Prozess;
/// IT-Desk hängt sein Hauptfenster ein. Wechselt das Programm sein Hauptfenster (z. B. nach der Anmeldung), wird das neue übernommen.
/// </summary>
public sealed partial class AppWindowTabViewModel : TabViewModel
{
    /// <summary>Eingebettetes Fremdfenster (Win32): bleibt im Hauptfenster.</summary>
    public override bool CanDetach => false;

    private readonly ConnectionType _type;
    private readonly Func<Process?> _start;
    private Process? _process;
    private DispatcherTimer? _watch;
    private bool _disposed;

    public AppWindowTabViewModel(MainViewModel main, Guid? entryId, string name, ConnectionType type, Func<Process?> start) : base(main)
    {
        EntryId = entryId;
        _type = type;
        _start = start;
        Title = name;
        ToolTip = name;
        main.PropertyChanged += OnMainChanged;
    }

    public Guid? EntryId { get; }
    public override Geometry Icon => Icons.ForType(_type);
    public override bool HasState => true;

    public override IBrush StateBrush => State switch
    {
        SessionState.Connecting => Palette.Pending,
        SessionState.Connected => Palette.Success,
        SessionState.Failed => Palette.Error,
        _ => Palette.Neutral,
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateBrush), nameof(IsLoading), nameof(IsEnded))]
    public partial SessionState State { get; set; } = SessionState.Connecting;

    public bool IsLoading => State == SessionState.Connecting;
    public bool IsEnded => State is SessionState.Disconnected or SessionState.Failed;

    [ObservableProperty] public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWindow))]
    public partial EmbeddedAppWindow? Window { get; set; }

    /// <summary>Native Fenster liegen über der Oberfläche – während eines Dialogs ausblenden.</summary>
    public bool ShowWindow => !Main.HasDialog && Window is not null;

    private void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.HasDialog)) OnPropertyChanged(nameof(ShowWindow));
    }

    public async Task StartAsync()
    {
        if (!OperatingSystem.IsWindows()) { Fail("Programme im Tab gibt es nur unter Windows."); return; }
        State = SessionState.Connecting;
        StatusText = "Programm wird gestartet …";
        Window = null;
        try { _process = _start(); }
        catch (Exception ex) { Fail($"Start fehlgeschlagen: {ex.Message}"); return; }
        if (_process is null) { Fail("Das Programm konnte nicht gestartet werden."); return; }

        var hwnd = await EmbeddedAppWindow.WaitForMainWindowAsync(_process, TimeSpan.FromSeconds(30));
        if (_disposed) { CloseProcess(); return; }
        if (hwnd == IntPtr.Zero)
        {
            Fail(_process.HasExited ? "Das Programm wurde beendet, bevor ein Fenster erschien." : "Das Programmfenster ist nicht erschienen.");
            return;
        }
        Window = new EmbeddedAppWindow(hwnd);
        State = SessionState.Connected;
        StatusText = "";
        _watch = new DispatcherTimer(TimeSpan.FromMilliseconds(700), DispatcherPriority.Background, (_, _) => Watch());
        _watch.Start();
    }

    /// <summary>Prozessende erkennen und ein neues Hauptfenster übernehmen.</summary>
    private void Watch()
    {
        if (_process is not { } p || !OperatingSystem.IsWindows()) return;
        p.Refresh();
        if (p.HasExited)
        {
            _watch?.Stop();
            Window = null;
            State = SessionState.Disconnected;
            StatusText = "Das Programm wurde beendet.";
            return;
        }
        var main = p.MainWindowHandle;
        if (main != IntPtr.Zero && (Window is null || (main != Window.Handle && !Window.IsAlive))) Window = new EmbeddedAppWindow(main);
    }

    [RelayCommand]
    private async Task Restart()
    {
        CloseProcess();
        await StartAsync();
    }

    private void Fail(string message)
    {
        State = SessionState.Failed;
        StatusText = message;
    }

    private void CloseProcess()
    {
        _watch?.Stop();
        if (OperatingSystem.IsWindows()) Window?.RequestClose();
        Window = null;
        if (_process is { } p)
        {
            _process = null;
            _ = Task.Run(async () =>
            {
                try
                {
                    // Erst höflich schließen, nach kurzer Zeit hart beenden.
                    if (!p.WaitForExit(3000)) p.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                finally { p.Dispose(); }
                await Task.CompletedTask;
            });
        }
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Main.PropertyChanged -= OnMainChanged;
        CloseProcess();
        base.Dispose();
    }
}
