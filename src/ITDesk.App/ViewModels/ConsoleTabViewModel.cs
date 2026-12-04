using System.Text;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Controls;
using ITDesk.Core;
using ITDesk.Protocols.Console;
using ITDesk.Terminal;

namespace ITDesk.App.ViewModels;

/// <summary>
/// Terminal-Tab ohne SSH: Telnet, serielle Konsole oder ein Kommandozeilenprogramm in der Pseudokonsole
/// (kubectl/docker exec, Azure Bastion, AWS SSM, ipmitool SOL, Datenbank-Clients).
/// Darstellung, Hervorhebung und Kopieren wie im SSH-Tab.
/// </summary>
public sealed partial class ConsoleTabViewModel : TabViewModel, ITerminalConnection
{
    private readonly Func<IConsoleTransport> _factory;
    private readonly ConnectionType _type;
    private IConsoleTransport? _transport;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    /// <param name="factory">Erzeugt für jeden (Neu-)Verbindungsversuch eine frische Verbindung.</param>
    public ConsoleTabViewModel(MainViewModel main, Guid? entryId, string name, ConnectionType type, string target, Func<IConsoleTransport> factory) : base(main)
    {
        EntryId = entryId;
        _type = type;
        _factory = factory;
        Target = target;
        Title = name;
        ToolTip = target;
        Terminal.Response += data => _transport?.Send(data);
        Terminal.TitleChanged += t => Dispatcher.UIThread.Post(() => ToolTip = t.Length > 0 ? $"{Target}\n{t}" : Target);
    }

    public TerminalEmulator Terminal { get; } = new(100, 30);
    public Guid? EntryId { get; }
    public string Target { get; }
    public event Action? Updated;

    // ---- Darstellung (aus den Terminal-Einstellungen) ----

    [ObservableProperty] public partial TerminalPalette Palette { get; set; } = TerminalPalette.Default;
    [ObservableProperty] public partial string FontFamily { get; set; } = TerminalFonts.Default;
    [ObservableProperty] public partial double FontSize { get; set; } = 14;
    [ObservableProperty] public partial TextHighlighter? Highlighter { get; set; }
    [ObservableProperty] public partial bool CopyOnSelect { get; set; }
    [ObservableProperty] public partial IBrush Background { get; set; } = new SolidColorBrush(Color.FromUInt32(0xFF000000 | TerminalPalette.Default.Background));

    public IReadOnlyList<HighlightRule>? HighlightRules { get; private set; }

    public void ApplyTerminalSettings(Services.TerminalSettings s, IReadOnlyList<HighlightRule>? rules)
    {
        var theme = TerminalThemes.Find(s.Theme);
        Palette = theme.Palette;
        Background = new SolidColorBrush(Color.FromUInt32(0xFF000000 | theme.Palette.Background));
        FontFamily = TerminalFonts.WithFallback(s.FontFamily);
        FontSize = Math.Clamp(s.FontSize, 8, 32);
        CopyOnSelect = s.CopyOnSelect;
        HighlightRules = rules;
        Highlighter = s.HighlightEnabled && rules is { Count: > 0 } ? new TextHighlighter(rules) : null;
        lock (Terminal.SyncRoot) Terminal.ScrollbackLimit = Math.Clamp(s.Scrollback, 500, 100_000);
        Updated?.Invoke();
    }

    public override Geometry Icon => Icons.ForType(_type);
    public override IBrush IconBrush => Icons.BrushForType(_type);
    public override bool HasState => true;

    public override IBrush StateBrush => State switch
    {
        SessionState.Connecting => Controls.Palette.Pending,
        SessionState.Connected => Controls.Palette.Success,
        SessionState.Failed => Controls.Palette.Error,
        _ => Controls.Palette.Neutral,
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateBrush), nameof(IsOffline), nameof(IsConnecting))]
    [NotifyCanExecuteChangedFor(nameof(ReconnectCommand))]
    public partial SessionState State { get; set; } = SessionState.Disconnected;

    public bool IsOffline => State is SessionState.Disconnected or SessionState.Failed;
    public bool IsConnecting => State == SessionState.Connecting;

    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    // ───────────────────────────── Verbinden ─────────────────────────────

    public async Task StartAsync()
    {
        if (_disposed || State == SessionState.Connecting) return;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        State = SessionState.Connecting;
        StatusText = $"Verbinde mit {Target} …";
        WriteInfo($"Verbinde mit {Target} …", "90");

        IConsoleTransport transport;
        try { transport = _factory(); }
        catch (Exception ex)
        {
            Fail(ex.Message);
            return;
        }
        transport.DataReceived += OnData;
        transport.Closed += error => OnClosed(transport, error);
        transport.Info += (text, warn) => Dispatcher.UIThread.Post(() => WriteInfo(text, warn ? "93" : "90"));
        int cols, rows;
        lock (Terminal.SyncRoot) (cols, rows) = (Terminal.Columns, Terminal.Rows);
        try
        {
            await transport.ConnectAsync(cols, rows, _cts.Token);
            if (_disposed) { transport.Dispose(); return; }
            _transport = transport;
            State = SessionState.Connected;
            StatusText = $"Verbunden: {transport.Description}";
        }
        catch (Exception ex)
        {
            transport.Dispose();
            if (!_disposed) Fail(ex is ConsoleConnectException ? ex.Message : $"Verbindung fehlgeschlagen: {ex.Message}");
        }
    }

    public Task HighlightTextAsync(string text) => Main.QuickHighlightAsync(text, EntryId);

    [RelayCommand(CanExecute = nameof(IsOffline))]
    private async Task Reconnect()
    {
        WriteInfo("", "0");
        await StartAsync();
    }

    private void Fail(string message)
    {
        State = SessionState.Failed;
        StatusText = message;
        WriteInfo(message, "91");
        WriteInfo("Enter drücken, um erneut zu verbinden.", "90");
    }

    private void OnData(ReadOnlyMemory<byte> data)
    {
        lock (Terminal.SyncRoot) Terminal.Feed(data.Span);
        Updated?.Invoke();
    }

    private void OnClosed(IConsoleTransport transport, string? error) => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed || !ReferenceEquals(_transport, transport)) return;
        transport.Dispose();
        _transport = null;
        State = error is null ? SessionState.Disconnected : SessionState.Failed;
        StatusText = error is null ? "Verbindung beendet." : $"Verbindung getrennt: {error}";
        WriteInfo(error is null ? "[Verbindung beendet]" : $"[{error}]", error is null ? "90" : "91");
        WriteInfo("Enter drücken, um erneut zu verbinden.", "90");
    });

    public void SendInput(string text)
    {
        if (_transport is { } t)
        {
            t.Send(Encoding.UTF8.GetBytes(text));
            return;
        }
        if (text == "\r" && IsOffline && !_disposed) _ = StartAsync();
    }

    public void ResizeTerminal(int columns, int rows)
    {
        lock (Terminal.SyncRoot) Terminal.Resize(columns, rows);
        _transport?.Resize(columns, rows);
        Updated?.Invoke();
    }

    private void WriteInfo(string text, string sgr)
    {
        lock (Terminal.SyncRoot)
        {
            if (Terminal.CursorX != 0) Terminal.Feed("\r\n");
            Terminal.Feed(text.Length == 0 ? "\r\n" : $"\e[0;{sgr}m{text}\e[0m\r\n");
        }
        Updated?.Invoke();
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts?.Cancel();
        _transport?.Dispose();
        _transport = null;
        base.Dispose();
    }
}
