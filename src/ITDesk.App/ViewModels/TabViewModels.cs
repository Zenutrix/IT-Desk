using System.Text;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Controls;
using ITDesk.Core;
using ITDesk.Protocols.Ssh;
using ITDesk.Terminal;
using ITDesk.App.Services;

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
    /// <summary>Symbolfarbe; null = Textfarbe des Themas.</summary>
    public virtual IBrush? IconBrush => null;
    public virtual bool CanClose => true;
    public virtual bool HasState => false;
    public virtual IBrush? StateBrush => null;

    [RelayCommand]
    private void Close() => Main.CloseTab(this);

    /// <summary>Kann in ein eigenes Fenster (z. B. auf einen zweiten Bildschirm). Eingebettete Fremdfenster bleiben im Hauptfenster.</summary>
    public virtual bool CanDetach => CanClose;

    /// <summary>Läuft in einem eigenen Fenster.</summary>
    [ObservableProperty]
    public partial bool IsDetached { get; set; }

    [RelayCommand]
    private void Detach() => Main.DetachTab(this);

    [RelayCommand]
    private void Dock() => Main.DockTab(this);

    /// <summary>Wird rechts in der geteilten Ansicht gezeigt (Markierung in der Tab-Leiste).</summary>
    [ObservableProperty]
    public partial bool IsSplitRight { get; set; }

    [RelayCommand]
    private void ShowRight() => Main.SplitRight(this);

    [RelayCommand]
    private void Unsplit() => Main.Unsplit();

    // ---- Befehlsbausteine (nur Terminal-Tabs zeigen die Schaltfläche) ----

    public System.Collections.ObjectModel.ObservableCollection<ITDesk.Core.CommandSnippet> Snippets => Main.CommandSnippets;
    public CommunityToolkit.Mvvm.Input.IAsyncRelayCommand ManageSnippetsCommand => Main.ManageSnippetsCommand;

    [RelayCommand]
    private void SendSnippet(ITDesk.Core.CommandSnippet? snippet)
    {
        if (snippet is null || this is not ITDesk.Terminal.ITerminalConnection terminal) return;
        var text = snippet.ToTerminalInput();
        if (text.Length > 0) terminal.SendInput(text);
    }

    public virtual void Dispose() => GC.SuppressFinalize(this);
}

public sealed class OverviewTabViewModel : TabViewModel
{
    public OverviewTabViewModel(MainViewModel main) : base(main) => Title = "Übersicht";

    public MainViewModel MainViewModel => Main;
    public override Geometry Icon => Icons.Info;
    public override bool CanClose => false;
}

public enum SessionState { Connecting, Connected, Disconnected, Failed }

/// <summary>Eingebettete SSH-Sitzung mit Terminal.</summary>
public sealed partial class SshTabViewModel : TabViewModel, ITerminalConnection
{
    private static readonly IBrush ConnectingBrush = Controls.Palette.Pending;
    private static readonly IBrush ConnectedBrush = Controls.Palette.Success;
    private static readonly IBrush DisconnectedBrush = Controls.Palette.Neutral;
    private static readonly IBrush FailedBrush = Controls.Palette.Error;

    private readonly Guid? _entryId;
    private readonly string _host;
    private readonly int _port;
    private readonly SshConnectOptions _template;
    private string? _username;
    private string? _password;
    private SshSession? _session;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    /// <param name="options">Ziel, Schlüssel, Agent, Jump-Host und Weiterleitungen; Benutzer/Passwort dürfen fehlen (werden abgefragt).</param>
    public SshTabViewModel(MainViewModel main, Guid? entryId, string name, SshConnectOptions options) : base(main)
    {
        _entryId = entryId;
        _template = options;
        _host = options.Host;
        _port = options.Port;
        _username = options.Username.Length > 0 ? options.Username : null;
        _password = options.Password;
        Title = name;
        UpdateToolTip();

        Terminal.Response += data => _session?.Send(data);
        Terminal.TitleChanged += t => Dispatcher.UIThread.Post(() => { TerminalTitle = t; UpdateToolTip(); });
    }

    public TerminalEmulator Terminal { get; } = new(100, 30);

    /// <summary>Zugehörige Sitzung (null bei Schnellverbindungen).</summary>
    public Guid? EntryId => _entryId;
    public event Action? Updated;

    /// <summary>Liefert den aktuellen Einmalcode der Sitzung (TOTP) – für Zwei-Faktor-Abfragen des Servers.</summary>
    public Func<Task<string?>>? OtpCode { get; init; }

    // ---- Darstellung (aus den Terminal-Einstellungen) ----

    [ObservableProperty] public partial TerminalPalette Palette { get; set; } = TerminalPalette.Default;
    [ObservableProperty] public partial string FontFamily { get; set; } = TerminalFonts.Default;
    [ObservableProperty] public partial double FontSize { get; set; } = 14;
    [ObservableProperty] public partial TextHighlighter? Highlighter { get; set; }
    [ObservableProperty] public partial bool CopyOnSelect { get; set; }
    [ObservableProperty] public partial CursorShape CursorStyle { get; set; }
    [ObservableProperty] public partial bool CursorBlink { get; set; }
    [ObservableProperty] public partial TerminalBellMode BellMode { get; set; } = TerminalBellMode.Visual;
    [ObservableProperty] public partial IBrush Background { get; set; } = new SolidColorBrush(Color.FromUInt32(0xFF000000 | TerminalPalette.Default.Background));

    /// <summary>Regelset für die Hervorhebung (bleibt beim Ändern der Einstellungen erhalten).</summary>
    public IReadOnlyList<HighlightRule>? HighlightRules { get; private set; }

    public void ApplyTerminalSettings(Services.TerminalSettings s, IReadOnlyList<HighlightRule>? rules)
    {
        var theme = TerminalThemes.Find(s.Theme);
        Palette = theme.Palette;
        Background = new SolidColorBrush(Color.FromUInt32(0xFF000000 | theme.Palette.Background));
        FontFamily = TerminalFonts.WithFallback(s.FontFamily);
        FontSize = Math.Clamp(s.FontSize, 8, 32);
        CopyOnSelect = s.CopyOnSelect;
        CursorStyle = s.CursorShape;
        CursorBlink = s.CursorBlink;
        BellMode = s.BellMode;
        HighlightRules = rules;
        Highlighter = s.HighlightEnabled && rules is { Count: > 0 } ? new TextHighlighter(rules) : null;
        lock (Terminal.SyncRoot) Terminal.ScrollbackLimit = Math.Clamp(s.Scrollback, TerminalProfile.MinScrollback, TerminalProfile.MaxScrollback);
        Updated?.Invoke();
    }

    public override Geometry Icon => Icons.Ssh;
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
            session.Info += (text, warn) => Dispatcher.UIThread.Post(() => WriteInfo(text, warn ? "93" : "90"));
            session.ForwardsChanged += () => Dispatcher.UIThread.Post(RefreshForwards);
            int cols, rows;
            lock (Terminal.SyncRoot) (cols, rows) = (Terminal.Columns, Terminal.Rows);

            try
            {
                await session.ConnectAsync(_template with { Username = _username!, Password = _password }, cols, rows, _cts.Token);
                if (_disposed)
                {
                    session.Dispose();
                    return;
                }
                _session = session;
                RefreshForwards();
                State = SessionState.Connected;
                StatusText = $"Verbunden mit {Target}";
                lock (Terminal.SyncRoot) (cols, rows) = (Terminal.Columns, Terminal.Rows);
                session.Resize(cols, rows);
                return;
            }
            catch (SshConnectException ex) when (ex.Kind == SshErrorKind.Authentication && ex.JumpHost is null && attempt < 3 && !_disposed)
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

    // ───────────────────────────── Port-Weiterleitungen ─────────────────────────────

    /// <summary>Weiterleitungen der laufenden Verbindung mit Zustand (für die Anzeige im Tab).</summary>
    public System.Collections.ObjectModel.ObservableCollection<ForwardRow> Forwards { get; } = [];

    public bool HasForwards => Forwards.Count > 0 || _template.Forwards.Count > 0;

    /// <summary>Kurzanzeige im Tab, z. B. „2/3 aktiv“.</summary>
    public string ForwardSummary
    {
        get
        {
            if (Forwards.Count == 0) return _template.Forwards.Count == 0 ? "Weiterleitungen" : $"{_template.Forwards.Count} inaktiv";
            var active = Forwards.Count(f => f.Status.State == ForwardState.Active);
            return $"{active}/{Forwards.Count} aktiv";
        }
    }

    public IBrush ForwardBrush =>
        Forwards.Count == 0 ? DisconnectedBrush
        : Forwards.Any(f => f.Status.State == ForwardState.Failed) ? FailedBrush
        : ConnectedBrush;

    /// <summary>Neue Weiterleitung im OpenSSH-Stil („-L 8080:intern:80“, „-D 1080“); gilt bis zum Trennen.</summary>
    [ObservableProperty]
    public partial string NewForwardSpec { get; set; } = "";

    [ObservableProperty]
    public partial string? ForwardError { get; set; }

    private void RefreshForwards()
    {
        Forwards.Clear();
        if (_session is { } s)
            foreach (var f in s.Forwards) Forwards.Add(new ForwardRow(f));
        OnPropertyChanged(nameof(HasForwards));
        OnPropertyChanged(nameof(ForwardSummary));
        OnPropertyChanged(nameof(ForwardBrush));
    }

    [RelayCommand]
    private void AddForward()
    {
        ForwardError = null;
        if (_session is not { } s) { ForwardError = "Nicht verbunden."; return; }
        if (!PortForwardSpec.TryParse(NewForwardSpec, out var pf, out var err)) { ForwardError = err; return; }
        var status = s.AddForward(pf!);
        if (status.State == ForwardState.Failed) ForwardError = status.LastError;
        else NewForwardSpec = "";
        RefreshForwards();
    }

    [RelayCommand]
    private void RemoveForward(ForwardRow? row)
    {
        if (row is null || _session is not { } s) return;
        s.RemoveForward(row.Status);
        RefreshForwards();
    }

    /// <summary>Markierten Text als Hervorhebungsregel übernehmen.</summary>
    public Task HighlightTextAsync(string text) => Main.QuickHighlightAsync(text, _entryId);

    /// <summary>Dateibrowser (SFTP) mit denselben Anmeldedaten öffnen.</summary>
    [RelayCommand]
    private void OpenFiles() =>
        Main.OpenSftpTab(_entryId, Title, _template with { Username = _username ?? "", Password = _password }, Main.EntryHasOtp(_entryId));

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
            // Zwei-Faktor: Einmalcode automatisch beantworten, wenn für die Sitzung ein OTP-Geheimnis hinterlegt ist.
            if (!prompt.Echo && OtpCode is not null && Totp.LooksLikeOtpPrompt(prompt.Prompt) && prompt.Host == _host.Trim().Trim('[', ']'))
            {
                if (await OtpCode() is { } code)
                {
                    WriteInfo("Einmalcode (OTP) automatisch gesendet.", "90");
                    return code;
                }
            }

            // Rückfrage eines Jump-Hosts: nicht mit den Anmeldedaten des Ziels verwechseln.
            var isTarget = prompt.Host == _host.Trim().Trim('[', ']');
            if (!isTarget)
            {
                var hopDlg = new PromptDialogViewModel($"Jump-Host {prompt.Host}", prompt.Instruction, prompt.Prompt, prompt.Echo);
                return await Main.ShowDialogAsync(hopDlg) ? hopDlg.Answer : null;
            }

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
        RefreshForwards();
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

/// <summary>Eine Port-Weiterleitung im Tab (Momentaufnahme des Zustands).</summary>
public sealed class ForwardRow(ForwardStatus status)
{
    public ForwardStatus Status { get; } = status;
    public string Text => Status.Forward.ToString();
    public string Spec => PortForwardSpec.Format(Status.Forward);

    public string StateText => Status.State switch
    {
        ForwardState.Active => Status.Connections switch { 0 => "aktiv", 1 => "aktiv · 1 Verbindung", var n => $"aktiv · {n} Verbindungen" },
        ForwardState.Failed => $"fehlgeschlagen: {Status.LastError}",
        ForwardState.Stopped => "beendet",
        _ => "startet …",
    };

    public IBrush StateBrush => Status.State switch
    {
        ForwardState.Active => Status.LastError is null ? Controls.Palette.Success : Controls.Palette.Pending,
        ForwardState.Failed => Controls.Palette.Error,
        _ => Controls.Palette.Neutral,
    };

    public string? ToolTip => Status.LastError is { } e ? $"Letzter Fehler: {e}" : null;
}
