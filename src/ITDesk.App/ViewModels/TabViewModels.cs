using System.Text;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Controls;
using ITDesk.Core;
using ITDesk.Protocols.Ssh;
using ITDesk.Terminal;

namespace ITDesk.App.ViewModels;

/// <summary>Ein Tab im Inhaltsbereich (Übersicht oder eingebettete Sitzung).</summary>
public abstract partial class TabViewModel(MainViewModel main) : ViewModelBase, IDisposable
{
    protected MainViewModel Main { get; } = main;

    [ObservableProperty]
    public partial string Title { get; set; } = "";

    [ObservableProperty]
    public partial string? ToolTip { get; set; }

    public abstract Geometry Icon { get; }
    public abstract IBrush IconBrush { get; }
    public virtual bool CanClose => true;
    public virtual bool HasState => false;
    public virtual IBrush? StateBrush => null;

    [RelayCommand]
    private void Close() => Main.CloseTab(this);

    public virtual void Dispose() => GC.SuppressFinalize(this);
}

public sealed class OverviewTabViewModel : TabViewModel
{
    public OverviewTabViewModel(MainViewModel main) : base(main) => Title = "Übersicht";

    public MainViewModel MainViewModel => Main;
    public override Geometry Icon => Icons.Info;
    public override IBrush IconBrush => Brushes.Gray;
    public override bool CanClose => false;
}

public enum SessionState { Connecting, Connected, Disconnected, Failed }

/// <summary>Eingebettete SSH-Sitzung mit Terminal.</summary>
public sealed partial class SshTabViewModel : TabViewModel, ITerminalConnection
{
    private static readonly IBrush ConnectingBrush = new SolidColorBrush(Color.Parse("#E6B450"));
    private static readonly IBrush ConnectedBrush = new SolidColorBrush(Color.Parse("#2FB37A"));
    private static readonly IBrush DisconnectedBrush = new SolidColorBrush(Color.Parse("#8A97A8"));
    private static readonly IBrush FailedBrush = new SolidColorBrush(Color.Parse("#E5534B"));

    private readonly Guid? _entryId;
    private readonly string _host;
    private readonly int _port;
    private string? _username;
    private string? _password;
    private SshSession? _session;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public SshTabViewModel(MainViewModel main, Guid? entryId, string name, string host, int? port, string? username, string? password) : base(main)
    {
        _entryId = entryId;
        _host = host;
        _port = port ?? 22;
        _username = username;
        _password = password;
        Title = name;
        UpdateToolTip();

        Terminal.Response += data => _session?.Send(data);
        Terminal.TitleChanged += t => Dispatcher.UIThread.Post(() => { TerminalTitle = t; UpdateToolTip(); });
    }

    public TerminalEmulator Terminal { get; } = new(100, 30);
    public event Action? Updated;

    public override Geometry Icon => Icons.Ssh;
    public override IBrush IconBrush => Icons.SshBrush;
    public override bool HasState => true;

    public override IBrush StateBrush => State switch
    {
        SessionState.Connecting => ConnectingBrush,
        SessionState.Connected => ConnectedBrush,
        SessionState.Failed => FailedBrush,
        _ => DisconnectedBrush,
    };

    public string Target => $"{(_username is { Length: > 0 } u ? u + "@" : "")}{_host}{(_port != 22 ? $":{_port}" : "")}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateBrush), nameof(IsOffline), nameof(IsConnecting))]
    [NotifyCanExecuteChangedFor(nameof(ReconnectCommand))]
    public partial SessionState State { get; set; } = SessionState.Disconnected;

    public bool IsOffline => State is SessionState.Disconnected or SessionState.Failed;
    public bool IsConnecting => State == SessionState.Connecting;

    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    public partial string? TerminalTitle { get; set; }

    private void UpdateToolTip() => ToolTip = TerminalTitle is { Length: > 0 } t ? $"{Target}\n{t}" : Target;

    // ───────────────────────────── Verbinden ─────────────────────────────

    public async Task StartAsync()
    {
        if (_disposed || State == SessionState.Connecting) return;

        if (string.IsNullOrEmpty(_username))
        {
            var dlg = new CredentialsDialogViewModel(Target, null, null, canSave: false);
            if (!await Main.ShowDialogAsync(dlg))
            {
                Fail("Anmeldung abgebrochen.");
                return;
            }
            _username = dlg.Username;
            _password = dlg.Password.Length > 0 ? dlg.Password : null;
            OnPropertyChanged(nameof(Target));
            UpdateToolTip();
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        State = SessionState.Connecting;
        StatusText = $"Verbinde mit {Target} …";
        WriteInfo($"Verbinde mit {Target} …", "90");

        for (var attempt = 0; ; attempt++)
        {
            var session = new SshSession { VerifyHostKey = VerifyHostKeyAsync, Prompt = PromptAsync };
            session.DataReceived += OnData;
            session.Closed += OnClosed;
            int cols, rows;
            lock (Terminal.SyncRoot) (cols, rows) = (Terminal.Columns, Terminal.Rows);

            try
            {
                await session.ConnectAsync(new SshConnectOptions(_host, _port, _username!, _password), cols, rows, _cts.Token);
                if (_disposed)
                {
                    session.Dispose();
                    return;
                }
                _session = session;
                State = SessionState.Connected;
                StatusText = $"Verbunden mit {Target}";
                lock (Terminal.SyncRoot) (cols, rows) = (Terminal.Columns, Terminal.Rows);
                session.Resize(cols, rows);
                return;
            }
            catch (SshConnectException ex) when (ex.Kind == SshErrorKind.Authentication && attempt < 3 && !_disposed)
            {
                session.Dispose();
                var message = _password is null ? "Bitte Passwort eingeben." : "Anmeldung fehlgeschlagen – bitte erneut versuchen.";
                var dlg = new CredentialsDialogViewModel(Target, _username, message, canSave: _entryId is not null);
                if (!await Main.ShowDialogAsync(dlg))
                {
                    Fail("Anmeldung abgebrochen.");
                    return;
                }
                _username = dlg.Username;
                _password = dlg.Password.Length > 0 ? dlg.Password : null;
                if (dlg.SavePassword && _password is not null && _entryId is { } id) await Main.SaveSessionPasswordAsync(id, _password);
            }
            catch (SshConnectException ex)
            {
                session.Dispose();
                if (!_disposed) Fail(ex.Message);
                return;
            }
            catch (Exception ex)
            {
                session.Dispose();
                if (!_disposed) Fail($"Verbindung fehlgeschlagen: {ex.Message}");
                return;
            }
        }
    }

    private bool CanReconnect() => IsOffline;

    [RelayCommand(CanExecute = nameof(CanReconnect))]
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

    private Task<bool> VerifyHostKeyAsync(HostKeyInfo key) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var store = Main.KnownHosts;
            var status = store.Check(key);
            if (status == HostKeyStatus.Trusted) return true;

            var dlg = new HostKeyDialogViewModel(key, status == HostKeyStatus.Changed, store.KnownFingerprint(key));
            if (!await Main.ShowDialogAsync(dlg)) return false;
            store.Trust(key);
            WriteInfo($"Host-Schlüssel gespeichert: {key.KeyType} {key.Fingerprint}", "90");
            return true;
        });

    private Task<string?> PromptAsync(SshPrompt prompt) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            // Passwortabfrage per keyboard-interactive: wie Anmeldedialog behandeln (inkl. „Passwort speichern“).
            if (!prompt.Echo && _password is null && prompt.Prompt.Contains("pass", StringComparison.OrdinalIgnoreCase))
            {
                var cred = new CredentialsDialogViewModel(Target, _username, "Bitte Passwort eingeben.", canSave: _entryId is not null);
                if (!await Main.ShowDialogAsync(cred)) return null;
                _password = cred.Password;
                if (cred.SavePassword && _entryId is { } id) await Main.SaveSessionPasswordAsync(id, _password);
                return _password;
            }

            var dlg = new PromptDialogViewModel(Target, prompt.Instruction, prompt.Prompt, prompt.Echo);
            return await Main.ShowDialogAsync(dlg) ? dlg.Answer : null;
        });

    // ───────────────────────────── Datenfluss ─────────────────────────────

    private void OnData(ReadOnlyMemory<byte> data)
    {
        lock (Terminal.SyncRoot) Terminal.Feed(data.Span);
        Updated?.Invoke();
    }

    private void OnClosed(string? error) => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed || _session is null) return;
        _session.Dispose();
        _session = null;
        State = error is null ? SessionState.Disconnected : SessionState.Failed;
        StatusText = error is null ? "Verbindung beendet." : $"Verbindung getrennt: {error}";
        WriteInfo(error is null ? "[Verbindung beendet]" : $"[Verbindung getrennt: {error}]", error is null ? "90" : "91");
        WriteInfo("Enter drücken, um erneut zu verbinden.", "90");
    });

    public void SendInput(string text)
    {
        if (_session is { } s)
        {
            s.Send(Encoding.UTF8.GetBytes(text));
            return;
        }
        if (text == "\r" && IsOffline && !_disposed) _ = StartAsync();
    }

    public void ResizeTerminal(int columns, int rows)
    {
        lock (Terminal.SyncRoot) Terminal.Resize(columns, rows);
        _session?.Resize(columns, rows);
        Updated?.Invoke();
    }

    /// <summary>Statuszeile lokal ins Terminal schreiben (grau bzw. rot).</summary>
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
        _session?.Dispose();
        _session = null;
        _password = null;
        base.Dispose();
    }
}
