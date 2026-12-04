using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Controls;
using ITDesk.Protocols.Rdp;
using ITDesk.Protocols.Ssh;

namespace ITDesk.App.ViewModels;

/// <summary>Eingebettete RDP-Sitzung (IronRDP) in einem Tab.</summary>
public sealed partial class RdpTabViewModel : TabViewModel, IRdpHost
{
    /// <summary>Schlüsseltyp, unter dem RDP-Zertifikate bei den bekannten Hosts gespeichert werden.</summary>
    public const string CertificateKeyType = "rdp-tls";

    private readonly Guid? _entryId;
    private readonly string _host;
    private readonly int _port;
    private string? _username;
    private string? _domain;
    private string? _password;
    private RdpSession? _session;
    private CancellationTokenSource? _cts;
    private readonly TaskCompletionSource _sizeKnown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _viewWidth = 1280, _viewHeight = 800;
    private double _viewScale = 1.0;
    private bool _disposed;

    public RdpTabViewModel(MainViewModel main, Guid? entryId, string name, string host, int port, string? username, string? domain, string? password)
        : base(main)
    {
        _entryId = entryId;
        _host = host;
        _port = port;
        _username = string.IsNullOrWhiteSpace(username) ? null : username.Trim();
        _domain = string.IsNullOrWhiteSpace(domain) ? null : domain.Trim();
        _password = password;
        Title = name;
        ToolTip = Target;
    }

    public Guid? EntryId => _entryId;

    /// <summary>Ton, Laufwerke, Smartcard, Systemtasten usw. aus der Sitzung.</summary>
    public RdpExtras Extras { get; init; } = RdpExtras.Default;

    /// <summary>Windows-Taste und Alt+Tab per Tastatur-Hook an den Server (nur Windows).</summary>
    public bool CaptureSystemKeys => Extras.SystemKeys && OperatingSystem.IsWindows();
    public override Geometry Icon => Icons.Rdp;
    public override IBrush IconBrush => Icons.RdpBrush;
    public override bool HasState => true;

    public override IBrush StateBrush => State switch
    {
        SessionState.Connecting => Controls.Palette.Pending,
        SessionState.Connected => Controls.Palette.Success,
        SessionState.Failed => Controls.Palette.Error,
        _ => Controls.Palette.Neutral,
    };

    public string Target
    {
        get
        {
            var user = _username is null ? "" : (_domain is { } d && !_username.Contains('\\') && !_username.Contains('@') ? $"{d}\\{_username}" : _username) + " @ ";
            return $"{user}{_host}{(_port != 3389 ? $":{_port}" : "")}";
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateBrush), nameof(IsOffline), nameof(IsConnecting), nameof(IsConnected))]
    [NotifyCanExecuteChangedFor(nameof(ReconnectCommand), nameof(SendCtrlAltDelCommand))]
    public partial SessionState State { get; set; } = SessionState.Disconnected;

    public bool IsOffline => State is SessionState.Disconnected or SessionState.Failed;
    public bool IsConnecting => State == SessionState.Connecting;
    public bool IsConnected => State == SessionState.Connected;

    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    /// <summary>Hinweis in der Kopfzeile während der Sitzung (z. B. fehlende Größenänderung).</summary>
    [ObservableProperty]
    public partial string? Hint { get; set; }

    public RdpSession? Session => _session;
    public event Action? SessionChanged;

    // ───────────────────────────── Verbinden ─────────────────────────────

    /// <param name="hostOverride">Anderer Server (Umleitung durch den Verbindungsbroker während der Sitzung).</param>
    public async Task StartAsync(string? hostOverride = null)
    {
        if (_disposed || State == SessionState.Connecting) return;

        if (_username is null)
        {
            var dlg = new CredentialsDialogViewModel(Target, null, null, canSave: false) { ForSsh = false };
            if (!await Main.ShowDialogAsync(dlg))
            {
                Fail("Anmeldung abgebrochen.");
                return;
            }
            _username = dlg.Username;
            _password = dlg.Password.Length > 0 ? dlg.Password : null;
            OnPropertyChanged(nameof(Target));
            ToolTip = Target;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        State = SessionState.Connecting;
        StatusText = $"Verbinde mit {Target} …";
        Hint = null;

        // Erst die Größe des Tabs abwarten (Layout), damit der Desktop gleich passt.
        await Task.WhenAny(_sizeKnown.Task, Task.Delay(1500));

        for (var attempt = 0; ; attempt++)
        {
            var session = new RdpSession { VerifyCertificate = VerifyCertificateAsync };
            session.Closed += error => Dispatcher.UIThread.Post(() => OnClosed(session, error));
            try
            {
                // HiDPI: Desktop in physischen Pixeln anfordern und dem Server die Skalierung melden.
                var options = new RdpConnectOptions(hostOverride ?? _host, hostOverride is null ? _port : 3389, _username, _domain, _password)
                {
                    Width = (int)Math.Round(_viewWidth * _viewScale),
                    Height = (int)Math.Round(_viewHeight * _viewScale),
                    ScaleFactor = RdpHelpers.ScalePercent(_viewScale),
                    Extras = Extras,
                };
                await session.ConnectAsync(options, _cts.Token);
                if (_disposed)
                {
                    session.Dispose();
                    return;
                }
                _session = session;
                State = SessionState.Connected;
                var redirected = session.ConnectedHost is { } ch && !string.Equals(ch, RdpHelpers.Unbracket(_host), StringComparison.OrdinalIgnoreCase);
                StatusText = $"Verbunden mit {Target}"
                    + (redirected ? $" (umgeleitet auf {session.ConnectedHost})" : "")
                    + (session.UsedKerberos ? " · Kerberos" : "");
                Hint = session.AudioWarning;
                SessionChanged?.Invoke();
                // Schon wieder beendet, bevor wir übernommen haben?
                if (session.HasClosed) OnClosed(session, session.CloseError);
                else if (PhysicalWidth != session.Width || PhysicalHeight != session.Height || session.ScaleFactor != 100)
                    ViewSizeChanged(_viewWidth, _viewHeight, _viewScale);
                return;
            }
            catch (RdpConnectException ex) when (ex.Kind == RdpErrorKind.NeedsExternal)
            {
                session.Dispose();
                if (!_disposed) await FallBackExternalAsync(ex.Message);
                return;
            }
            catch (RdpConnectException ex) when (ex.Kind == RdpErrorKind.Authentication && attempt < 3 && !_disposed)
            {
                session.Dispose();
                var message = _password is null ? "Bitte Passwort eingeben." : $"{ex.Message} Bitte erneut versuchen.";
                var dlg = new CredentialsDialogViewModel(Target, _username, message, canSave: _entryId is not null) { ForSsh = false };
                if (!await Main.ShowDialogAsync(dlg))
                {
                    Fail("Anmeldung abgebrochen.");
                    return;
                }
                _username = dlg.Username;
                _password = dlg.Password.Length > 0 ? dlg.Password : null;
                OnPropertyChanged(nameof(Target));
                ToolTip = Target;
                if (dlg.SavePassword && _password is not null && _entryId is { } id) await Main.SaveSessionPasswordAsync(id, _password);
                StatusText = $"Verbinde mit {Target} …";
            }
            catch (RdpConnectException ex)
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
    private Task Reconnect() => StartAsync();

    public void RequestReconnect()
    {
        if (IsOffline && !_disposed) _ = StartAsync();
    }

    /// <summary>Dieselbe Sitzung extern (mstsc / FreeRDP) starten.</summary>
    [RelayCommand]
    private Task OpenExternal() => Main.ConnectExternalAsync(_entryId);

    public bool HasEntry => _entryId is not null;

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private void SendCtrlAltDel() => _session?.SendCtrlAltDel();

    /// <summary>Eingebettet nicht möglich: automatisch extern (mstsc / FreeRDP) starten.</summary>
    private async Task FallBackExternalAsync(string reason)
    {
        State = SessionState.Failed;
        if (_entryId is null)
        {
            StatusText = $"{reason} Bitte extern verbinden (mstsc / FreeRDP).";
            return;
        }
        StatusText = $"{reason} Die Sitzung wurde extern geöffnet (mstsc / FreeRDP).";
        await Main.ConnectExternalAsync(_entryId);
    }

    private void Fail(string message)
    {
        State = SessionState.Failed;
        StatusText = $"{message} – Enter drücken oder „Erneut verbinden“.";
    }

    private void OnClosed(RdpSession session, string? error)
    {
        if (_disposed || !ReferenceEquals(session, _session)) return;
        _session = null;
        session.Dispose();
        SessionChanged?.Invoke();
        if (session.RedirectedTo is { } target)
        {
            // Verbindungsbroker leitet während der Sitzung um: direkt beim Zielserver neu anmelden.
            State = SessionState.Disconnected;
            StatusText = $"Umgeleitet auf {target} …";
            _ = StartAsync(target);
            return;
        }
        if (session.RedirectFailed)
        {
            _ = FallBackExternalAsync("Der Verbindungsbroker leitet so um, dass eingebettet nicht gefolgt werden kann.");
            return;
        }
        State = error is null ? SessionState.Disconnected : SessionState.Failed;
        StatusText = error is null
            ? "Sitzung beendet bzw. getrennt – Enter drücken oder „Erneut verbinden“."
            : $"Verbindung getrennt: {error} – Enter drücken oder „Erneut verbinden“.";
    }

    // ───────────────────────────── Größe ─────────────────────────────

    private int PhysicalWidth => (int)Math.Round(_viewWidth * _viewScale);
    private int PhysicalHeight => (int)Math.Round(_viewHeight * _viewScale);

    /// <param name="scale">Skalierungsfaktor der Oberfläche (1,0 = 96 DPI).</param>
    public void ViewSizeChanged(int width, int height, double scale)
    {
        if (width < 50 || height < 50) return;
        _viewWidth = width;
        _viewHeight = height;
        _viewScale = double.IsFinite(scale) && scale > 0 ? scale : 1.0;
        _sizeKnown.TrySetResult();
        if (_session is not { IsConnected: true } s) return;
        if (s.Resize(PhysicalWidth, PhysicalHeight, RdpHelpers.ScalePercent(_viewScale)))
        {
            Hint = null;
            return;
        }
        // Display Control ist kurz nach dem Verbinden evtl. noch nicht bereit – einmal später erneut versuchen.
        var attempt = ++_resizeAttempt;
        _ = RetryResizeAsync(s, attempt);
    }

    private int _resizeAttempt;

    private async Task RetryResizeAsync(RdpSession session, int attempt)
    {
        await Task.Delay(2000);
        if (_disposed || attempt != _resizeAttempt || !ReferenceEquals(session, _session) || !session.IsConnected) return;
        Hint = session.Resize(PhysicalWidth, PhysicalHeight, RdpHelpers.ScalePercent(_viewScale))
            ? null
            : "Der Server unterstützt keine dynamische Größenänderung – das Bild wird verkleinert. Nach dem nächsten Verbinden passt die Größe wieder.";
    }

    // ───────────────────────────── Zertifikat ─────────────────────────────

    /// <summary>Nicht vertrauenswürdiges Zertifikat: wie bei SSH einmal bestätigen, danach merken (Trust on first use).</summary>
    private Task<bool> VerifyCertificateAsync(RdpCertificateInfo cert) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var store = Main.KnownHosts;
            var key = new HostKeyInfo(cert.Host, cert.Port, CertificateKeyType, cert.Fingerprint, 0);
            var status = store.Check(key);
            if (status == HostKeyStatus.Trusted) return true;

            var changed = status == HostKeyStatus.Changed;
            var known = changed ? store.KnownFingerprint(key) : null;
            var text =
                (changed
                    ? "Der Server legt ein anderes Zertifikat vor als bei der letzten Verbindung. Das kann ein erneuertes Zertifikat sein – oder ein Angriff (Man-in-the-Middle). Verbinde nur, wenn du die Änderung bestätigen kannst."
                    : "Das Zertifikat des Servers ist nicht vertrauenswürdig" + (cert.Problem is { } p ? $" ({p})" : "") + ". Bei RDP-Servern ist ein selbstsigniertes Zertifikat üblich – vergleiche den Fingerabdruck, bevor du vertraust.")
                + $"\n\nServer: {cert.Host}{(cert.Port != 3389 ? $":{cert.Port}" : "")}"
                + $"\nAusgestellt für: {cert.Subject}"
                + $"\nAussteller: {cert.Issuer}"
                + $"\nGültig bis: {cert.NotAfter:dd.MM.yyyy}"
                + $"\nFingerabdruck: {cert.Fingerprint}"
                + (known is not null ? $"\nBisher: {known}" : "");
            var dlg = new ConfirmDialogViewModel(changed ? "Zertifikat hat sich geändert!" : "Unbekanntes Zertifikat", text,
                changed ? "Neues Zertifikat akzeptieren" : "Vertrauen und verbinden", danger: changed, Icons.Key);
            if (!await Main.ShowDialogAsync(dlg)) return false;
            store.Trust(key);
            return true;
        });

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts?.Cancel();
        var session = _session;
        _session = null;
        if (session is not null) _ = session.DisconnectAsync();
        _password = null;
        base.Dispose();
    }
}
