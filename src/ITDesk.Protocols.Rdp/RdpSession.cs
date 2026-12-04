using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Devolutions.IronRdp;

namespace ITDesk.Protocols.Rdp;

/// <summary>
/// Eingebettete RDP-Sitzung auf Basis von IronRDP: Verbindungsaufbau (TLS + NLA/CredSSP) mit eigener Zertifikatsprüfung,
/// Bildpuffer, Tastatur (Scancodes), Maus, Größenänderung über Display Control, Zwischenablage (Windows) und sauberes Trennen.
/// Ereignisse kommen auf Hintergrund-Threads.
/// </summary>
public sealed class RdpSession : IDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private const int BytesPerPixel = 4;

    private readonly Lock _stageLock = new();   // ActiveStage, DecodedImage, InputDatabase (nicht threadsicher)
    private readonly Lock _frameLock = new();   // verwalteter Bildpuffer
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<RdpScancode> _pressedKeys = [];
    private readonly HashSet<RdpMouseButton> _pressedButtons = [];

    private TcpClient? _tcp;
    private SslStream? _ssl;
    private Framed<SslStream>? _framed;
    private ActiveStage? _stage;
    private DecodedImage? _image;
    private InputDatabase? _input;
    private WinCliprdr? _cliprdr;
    private byte[] _frame = [];
    private int _width, _height;
    private Task? _readLoop;
    private Thread? _clipboardThread;
    private volatile bool _connected;
    private bool _nativeDisposed;
    private int _closed;
    private bool _disposed;

    /// <summary>Prüft ein nicht vertrauenswürdiges Serverzertifikat; true = trotzdem verbinden. Ohne Rückruf wird abgelehnt.</summary>
    public Func<RdpCertificateInfo, Task<bool>>? VerifyCertificate { get; init; }

    /// <summary>Text-Zwischenablage mit dem Server teilen (nur Windows).</summary>
    public bool EnableClipboard { get; init; } = true;

    /// <summary>Bildbereich wurde aktualisiert.</summary>
    public event Action<RdpRect>? FrameUpdated;

    /// <summary>Desktopgröße hat sich geändert (neue Breite, Höhe); der Bildpuffer ist bereits angepasst.</summary>
    public event Action<int, int>? DesktopResized;

    /// <summary>Zeigerform hat sich geändert.</summary>
    public event Action<RdpPointer>? PointerChanged;

    /// <summary>Verbindung beendet: null = regulär getrennt, sonst Fehlertext.</summary>
    public event Action<string?>? Closed;

    public bool IsConnected => _connected;

    /// <summary>Sitzung ist beendet (auch wenn <see cref="Closed"/> vor dem Abonnieren kam).</summary>
    public bool HasClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>Fehlertext beim Beenden (null = regulär).</summary>
    public string? CloseError { get; private set; }
    public int Width => _width;
    public int Height => _height;

    /// <summary>Zwischenablage aktiv (Windows und Kanal erfolgreich eingerichtet).</summary>
    public bool ClipboardActive => _cliprdr is not null;

    /// <summary>True, sobald der Server dynamische Größenänderung (Display Control) anbietet.</summary>
    public bool CanResize
    {
        get
        {
            lock (_stageLock)
            {
                if (_stage is null || _nativeDisposed) return false;
                try { return _stage.DisplayControlState == DisplayControlState.Ready; }
                catch (IronRdpException) { return false; }
            }
        }
    }

    // ───────────────────────────── Verbinden ─────────────────────────────

    public async Task ConnectAsync(RdpConnectOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var token = linked.Token;
        var host = RdpHelpers.Unbracket(options.Host);
        var duringAuth = false;

        try
        {
            var (user, domain) = RdpHelpers.SplitUser(options.Username, options.Domain);
            var (width, height) = RdpHelpers.NormalizeSize(options.Width, options.Height);
            var config = BuildConfig(user, domain, options.Password, width, height);

            // TCP
            _tcp = new TcpClient { NoDelay = true };
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(ConnectTimeout);
                try
                {
                    await _tcp.ConnectAsync(host, options.Port, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException();
                }
            }
            var clientAddr = _tcp.Client.LocalEndPoint?.ToString() ?? throw new IOException("Kein lokaler Endpunkt.");

            // X.224-Aushandlung bis zum TLS-Upgrade
            var connector = ClientConnector.New(config, clientAddr);
            connector.WithDynamicChannelDisplayControl();
            AttachClipboard(connector);

            var writeBuf = WriteBuf.New();
            var framedTcp = new Framed<NetworkStream>(_tcp.GetStream());
            while (!connector.ShouldPerformSecurityUpgrade())
                await Connection.SingleSequenceStep(connector, writeBuf, framedTcp, token).ConfigureAwait(false);

            // TLS mit eigener Zertifikatsprüfung (IronRDP selbst prüft nichts)
            var serverPublicKey = await UpgradeToTlsAsync(host, options.Port, token).ConfigureAwait(false);
            var framed = new Framed<SslStream>(_ssl!);
            connector.MarkSecurityUpgradeAsDone();

            // NLA (CredSSP) – hier gehen die Zugangsdaten an den Server
            if (connector.ShouldPerformCredssp())
            {
                duringAuth = true;
                await PerformCredsspAsync(connector, host, serverPublicKey, writeBuf, framed, token).ConfigureAwait(false);
                if (connector.ShouldPerformCredssp()) connector.MarkCredsspAsDone();
            }

            // Restliche Verbindungsphasen (Lizenzierung, Fähigkeiten, Finalisierung)
            while (!connector.DynState.IsTerminal())
                await Connection.SingleSequenceStep(connector, writeBuf, framed, token).ConfigureAwait(false);
            duringAuth = false;

            var state = connector.ConsumeAndCastToClientConnectorState();
            ConnectionResult result = state.EnumType switch
            {
                ClientConnectorStateType.Connected => state.GetConnectedResult(),
                ClientConnectorStateType.Redirected => throw new ServerRedirectionException(state.GetRedirectedResult()),
                _ => throw new RdpConnectException(RdpErrorKind.Other, "Verbindungsaufbau fehlgeschlagen."),
            };

            lock (_stageLock)
            {
                var size = result.DesktopSize;
                _width = size.Width;
                _height = size.Height;
                _image = DecodedImage.New(PixelFormat.BgrA32, size.Width, size.Height);
                _stage = ActiveStage.New(result);
                _input = InputDatabase.New();
            }
            lock (_frameLock) _frame = new byte[_width * _height * BytesPerPixel];
            _framed = framed;
            _connected = true;

            _readLoop = Task.Run(ReadLoopAsync);
            if (_cliprdr is not null)
            {
                _clipboardThread = new Thread(ClipboardLoop) { IsBackground = true, Name = "RDP-Zwischenablage" };
                _clipboardThread.Start();
            }
        }
        catch (Exception ex)
        {
            CloseTransport();
            DisposeNative();
            if (token.IsCancellationRequested) throw new RdpConnectException(RdpErrorKind.Canceled, "Verbindungsaufbau abgebrochen.", ex);
            throw RdpHelpers.Describe(ex, duringAuth);
        }
    }

    private static Config BuildConfig(string user, string? domain, string? password, int width, int height)
    {
        var b = ConfigBuilder.New();
        b.WithUsernameAndPassword(user, password ?? "");
        if (domain is not null) b.Domain = domain;
        b.SetDesktopSize((ushort)height, (ushort)width);
        b.ClientName = ClientName();
        b.ClientDir = "C:\\Windows\\System32\\mstscax.dll";
        b.PerformanceFlags = PerformanceFlags.NewDefault();
        b.EnableTls = true;
        b.EnableCredssp = true;
        b.Autologon = !string.IsNullOrEmpty(password);
        b.EnableServerPointer = true;
        b.PointerSoftwareRendering = false;
        b.KeyboardType = KeyboardType.IbmEnhanced;
        b.KeyboardFunctionalKeysCount = 12;
        b.KeyboardSubtype = 0;
        b.KeyboardLayout = KeyboardLayout.Current();
        return b.Build();
    }

    /// <summary>Rechnername für den Server (höchstens 15 Zeichen wie NetBIOS).</summary>
    private static string ClientName()
    {
        var name = Environment.MachineName;
        return name.Length > 15 ? name[..15] : name;
    }

    private void AttachClipboard(ClientConnector connector)
    {
        if (!EnableClipboard || !OperatingSystem.IsWindows()) return;
        try
        {
            var cliprdr = WinCliprdr.New();
            connector.AttachStaticCliprdr(cliprdr.BackendFactory().BuildCliprdr());
            _cliprdr = cliprdr;
        }
        catch (Exception)
        {
            // Zwischenablage ist optional – Sitzung läuft auch ohne.
            _cliprdr = null;
        }
    }

    private async Task<byte[]> UpgradeToTlsAsync(string host, int port, CancellationToken ct)
    {
        X509Certificate2? cert = null;
        var errors = SslPolicyErrors.None;
        _ssl = new SslStream(_tcp!.GetStream(), leaveInnerStreamOpen: false);
        await _ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            AllowTlsResume = false,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            // Hier nur merken; entschieden wird nach dem Handshake (asynchron, ggf. mit Rückfrage).
            RemoteCertificateValidationCallback = (_, c, _, e) =>
            {
                if (c is not null) cert = new X509Certificate2(c);
                errors = e;
                return true;
            },
        }, ct).ConfigureAwait(false);

        if (cert is null) throw new RdpConnectException(RdpErrorKind.CertificateRejected, "Der Server hat kein Zertifikat vorgelegt.");

        using (cert)
        {
            if (errors != SslPolicyErrors.None)
            {
                var info = DescribeCertificate(cert, host, port, errors);
                var accept = VerifyCertificate is { } verify && await verify(info).ConfigureAwait(false);
                if (!accept)
                    throw new RdpConnectException(RdpErrorKind.CertificateRejected, "Das Zertifikat des Servers wurde nicht bestätigt – Verbindung abgebrochen.");
            }
            return cert.GetPublicKey();
        }
    }

    /// <summary>Zertifikatsdaten für die Rückfrage aufbereiten.</summary>
    public static RdpCertificateInfo DescribeCertificate(X509Certificate2 cert, string host, int port, SslPolicyErrors errors)
    {
        ArgumentNullException.ThrowIfNull(cert);
        var problems = new List<string>();
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors)) problems.Add("nicht von einer vertrauenswürdigen Stelle ausgestellt (z. B. selbstsigniert)");
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) problems.Add("Name passt nicht zum Host");
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)) problems.Add("kein Zertifikat");
        return new RdpCertificateInfo(host, port, cert.Subject, cert.Issuer, cert.NotAfter, Fingerprint(cert.RawData),
            errors == SslPolicyErrors.None, problems.Count > 0 ? string.Join(", ", problems) : null);
    }

    /// <summary>SHA-256-Fingerabdruck wie bei SSH: „SHA256:“ + Base64 ohne Füllzeichen.</summary>
    public static string Fingerprint(ReadOnlySpan<byte> rawCertificate) =>
        "SHA256:" + Convert.ToBase64String(SHA256.HashData(rawCertificate)).TrimEnd('=');

    private static async Task PerformCredsspAsync(ClientConnector connector, string host, byte[] serverPublicKey, WriteBuf writeBuf,
        Framed<SslStream> framed, CancellationToken ct)
    {
        var init = CredsspSequence.Init(connector, host, serverPublicKey, CredsspPackage.Ntlm, null!);
        var sequence = init.GetCredsspSequence();
        var tsRequest = init.GetTsRequest();

        while (true)
        {
            ClientState clientState;
            using (var generator = sequence.ProcessTsRequest(tsRequest))
            {
                var state = generator.Start();
                if (!state.IsCompleted())
                    throw new RdpConnectException(RdpErrorKind.Authentication, "Der Server verlangt eine Kerberos-Anmeldung – das wird eingebettet noch nicht unterstützt. Bitte extern verbinden.");
                clientState = state.ClientStateIfCompleted;
            }

            writeBuf.Clear();
            var written = sequence.HandleProcessResult(clientState, writeBuf);
            if (written.Size.IsSome())
            {
                var response = new byte[(int)written.Size.Get()];
                writeBuf.ReadIntoBuf(response);
                await framed.Write(response).ConfigureAwait(false);
            }

            var hint = sequence.NextPduHint();
            if (hint is null) break;
            var pdu = await framed.ReadByHint(hint, ct).ConfigureAwait(false);
            var decoded = sequence.DecodeServerMessage(pdu);
            if (decoded is null) break;
            tsRequest = decoded;
        }
    }

    // ───────────────────────────── Laufende Sitzung ─────────────────────────────

    private async Task ReadLoopAsync()
    {
        string? error = null;
        try
        {
            var token = _cts.Token;
            while (!token.IsCancellationRequested)
            {
                var (action, payload) = await _framed!.ReadPdu(token).ConfigureAwait(false);
                ActiveStageOutputIterator outputs;
                lock (_stageLock)
                {
                    if (_nativeDisposed) return;
                    outputs = _stage!.Process(_image!, action, payload);
                }
                if (!await HandleOutputsAsync(outputs).ConfigureAwait(false)) break;
            }
        }
        catch (Exception ex) when (_cts.IsCancellationRequested && ex is OperationCanceledException or ObjectDisposedException or IOException or IronRdpLibException)
        {
            // regulär getrennt
        }
        catch (Exception ex)
        {
            error = RdpHelpers.Describe(ex).Message;
        }
        finally
        {
            _connected = false;
            RaiseClosed(error);
        }
    }

    /// <summary>Ausgaben der Sitzung verarbeiten; false = Sitzung beendet.</summary>
    private async Task<bool> HandleOutputsAsync(ActiveStageOutputIterator outputs)
    {
        using (outputs)
        {
            while (!outputs.IsEmpty())
            {
                using var output = outputs.Next();
                if (output is null) break;
                switch (output.EnumType)
                {
                    case ActiveStageOutputType.ResponseFrame:
                        await WriteAsync(ToBytes(output.ResponseFrame)).ConfigureAwait(false);
                        break;
                    case ActiveStageOutputType.GraphicsUpdate:
                        CopyRegion(output.GraphicsUpdate);
                        break;
                    case ActiveStageOutputType.PointerDefault:
                        PointerChanged?.Invoke(new RdpPointer(RdpPointerKind.Default));
                        break;
                    case ActiveStageOutputType.PointerHidden:
                        PointerChanged?.Invoke(new RdpPointer(RdpPointerKind.Hidden));
                        break;
                    case ActiveStageOutputType.PointerBitmap:
                        using (var p = output.PointerBitmap)
                            PointerChanged?.Invoke(new RdpPointer(RdpPointerKind.Bitmap, p.Width, p.Height, p.HotspotX, p.HotspotY, ToBytes(p.Data)));
                        break;
                    case ActiveStageOutputType.DeactivateAll:
                        await ReactivateAsync().ConfigureAwait(false);
                        break;
                    case ActiveStageOutputType.Terminate:
                        return false;
                }
            }
        }
        return true;
    }

    private void CopyRegion(InclusiveRectangle rect)
    {
        RdpRect? clipped;
        lock (_stageLock)
        {
            if (_nativeDisposed || _image is null) return;
            clipped = new RdpRect(rect.Left, rect.Top, rect.Right, rect.Bottom).Clip(_width, _height);
            if (clipped is null) return;
            lock (_frameLock)
            {
                if (_frame.Length != _width * _height * BytesPerPixel) return;
                _image.CopyRectInto(rect, _frame, (nuint)(_width * BytesPerPixel));
            }
        }
        FrameUpdated?.Invoke(clipped.Value);
    }

    /// <summary>Server hat die Sitzung deaktiviert (z. B. nach Größenänderung): neue Aktivierung, neuer Bildpuffer.</summary>
    private async Task ReactivateAsync()
    {
        ConnectionActivationSequence sequence;
        lock (_stageLock)
        {
            if (_nativeDisposed) return;
            sequence = _stage!.CreateConnectionActivation();
        }
        var writeBuf = WriteBuf.New();
        while (sequence.State.Type != ConnectionActivationStateType.Finalized)
            await Connection.SingleSequenceStep(sequence, writeBuf, _framed!, _cts.Token).ConfigureAwait(false);

        var finalized = sequence.State.Finalized;
        var size = finalized.DesktopSize;
        lock (_stageLock)
        {
            if (_nativeDisposed) return;
            var old = _image;
            _image = DecodedImage.New(PixelFormat.BgrA32, size.Width, size.Height);
            old?.Dispose();
            _stage!.Reactivate(sequence.IoChannelId, sequence.UserChannelId, finalized.ShareId, finalized.EnableServerPointer,
                finalized.PointerSoftwareRendering, finalized.StaticChannelChunkSize, finalized.WindowSupportLevel);
            _stage.EnableServerPointer = finalized.EnableServerPointer;
            _width = size.Width;
            _height = size.Height;
            lock (_frameLock) _frame = new byte[_width * _height * BytesPerPixel];
        }
        DesktopResized?.Invoke(size.Width, size.Height);
    }

    /// <summary>
    /// Bereich des Bildpuffers (BGRA, 4 Byte pro Pixel) in einen Zielpuffer gleicher Größe kopieren, z. B. eine gesperrte WriteableBitmap.
    /// False, wenn die Größe nicht (mehr) passt – dann Ziel neu anlegen und alles kopieren.
    /// </summary>
    public unsafe bool CopyTo(nint destination, int destStride, int destWidth, int destHeight, RdpRect region)
    {
        lock (_frameLock)
        {
            var w = _width;
            var h = _height;
            if (w == 0 || destWidth != w || destHeight != h || _frame.Length != w * h * BytesPerPixel || destStride < w * BytesPerPixel) return false;
            if (region.Clip(w, h) is not { } r) return true;
            var srcStride = w * BytesPerPixel;
            var rowBytes = r.Width * BytesPerPixel;
            fixed (byte* src = _frame)
            {
                for (var y = r.Top; y <= r.Bottom; y++)
                    Buffer.MemoryCopy(src + (long)y * srcStride + r.Left * BytesPerPixel, (byte*)destination + (long)y * destStride + r.Left * BytesPerPixel, rowBytes, rowBytes);
            }
            return true;
        }
    }

    // ───────────────────────────── Eingaben ─────────────────────────────

    /// <summary>Taste drücken/loslassen. Wiederholtes Drücken (Autorepeat) wird als erneutes „gedrückt“ gesendet.</summary>
    public void SendKey(RdpScancode key, bool pressed)
    {
        if (!_connected) return;
        byte[]? bytes;
        lock (_stageLock)
        {
            if (_nativeDisposed || _input is null) return;
            var scancode = Scancode.FromU8(key.Extended, key.Code);
            if (pressed && !_pressedKeys.Add(key))
            {
                // Autorepeat: die Eingabedatenbank meldet bereits gedrückte Tasten nicht erneut –
                // daher über eine frische Datenbank nur das „gedrückt“ kodieren.
                var repeat = InputDatabase.New();
                bytes = Encode(repeat.Apply(scancode.AsOperationKeyPressed()));
            }
            else
            {
                if (!pressed) _pressedKeys.Remove(key);
                bytes = Encode(_input.Apply(pressed ? scancode.AsOperationKeyPressed() : scancode.AsOperationKeyReleased()));
            }
        }
        Send(bytes);
    }

    /// <summary>Zeichen direkt als Unicode senden (für Zeichen ohne Scancode, z. B. aus einer Eingabemethode).</summary>
    public void SendUnicode(char c)
    {
        if (!_connected) return;
        byte[]? down, up;
        lock (_stageLock)
        {
            if (_nativeDisposed || _input is null) return;
            var ch = Devolutions.IronRdp.Char.New(c);
            down = Encode(_input.Apply(ch.AsOperationUnicodeKeyPressed()));
            up = Encode(_input.Apply(ch.AsOperationUnicodeKeyReleased()));
        }
        Send(down);
        Send(up);
    }

    public void SendMouseMove(int x, int y)
    {
        if (!_connected) return;
        byte[]? bytes;
        lock (_stageLock)
        {
            if (_nativeDisposed || _input is null) return;
            var px = (ushort)Math.Clamp(x, 0, Math.Max(0, _width - 1));
            var py = (ushort)Math.Clamp(y, 0, Math.Max(0, _height - 1));
            bytes = Encode(_input.Apply(MousePosition.New(px, py).AsMoveOperation()));
        }
        Send(bytes);
    }

    public void SendMouseButton(RdpMouseButton button, bool pressed)
    {
        if (!_connected) return;
        byte[]? bytes;
        lock (_stageLock)
        {
            if (_nativeDisposed || _input is null) return;
            if (pressed) _pressedButtons.Add(button); else _pressedButtons.Remove(button);
            var b = MouseButton.New(button switch
            {
                RdpMouseButton.Middle => MouseButtonType.Middle,
                RdpMouseButton.Right => MouseButtonType.Right,
                RdpMouseButton.X1 => MouseButtonType.X1,
                RdpMouseButton.X2 => MouseButtonType.X2,
                _ => MouseButtonType.Left,
            });
            bytes = Encode(_input.Apply(pressed ? b.AsOperationMouseButtonPressed() : b.AsOperationMouseButtonReleased()));
        }
        Send(bytes);
    }

    /// <summary>Mausrad; <paramref name="units"/> in RDP-Einheiten (120 pro Raste, positiv = nach oben bzw. rechts).</summary>
    public void SendWheel(bool vertical, short units)
    {
        if (!_connected || units == 0) return;
        byte[]? bytes;
        lock (_stageLock)
        {
            if (_nativeDisposed || _input is null) return;
            bytes = Encode(_input.Apply(WheelRotations.New(vertical, units).AsOperation()));
        }
        Send(bytes);
    }

    /// <summary>Alle gedrückten Tasten und Maustasten loslassen (z. B. wenn das Fenster den Fokus verliert).</summary>
    public void ReleaseAll()
    {
        List<RdpScancode> keys;
        List<RdpMouseButton> buttons;
        lock (_stageLock)
        {
            keys = [.. _pressedKeys];
            buttons = [.. _pressedButtons];
        }
        foreach (var k in keys) SendKey(k, false);
        foreach (var b in buttons) SendMouseButton(b, false);
    }

    /// <summary>Strg+Alt+Entf an den Server senden (lokal nicht abfangbar).</summary>
    public void SendCtrlAltDel()
    {
        RdpScancode ctrl = new(0x1D), alt = new(0x38), del = new(0x53, true);
        SendKey(ctrl, true);
        SendKey(alt, true);
        SendKey(del, true);
        SendKey(del, false);
        SendKey(alt, false);
        SendKey(ctrl, false);
    }

    private static byte[]? Encode(FastPathInputEventIterator events)
    {
        using var frame = events.Encode();
        return frame.Size == 0 ? null : ToBytes(frame);
    }

    private void Send(byte[]? bytes)
    {
        if (bytes is { Length: > 0 }) _ = WriteAsync(bytes);
    }

    private async Task WriteAsync(byte[] data)
    {
        if (data.Length == 0 || _framed is not { } framed) return;
        try
        {
            await framed.Write(data).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Schreibfehler zeigen sich auch in der Leseschleife – dort wird die Sitzung beendet.
        }
    }

    // ───────────────────────────── Größe ─────────────────────────────

    /// <summary>
    /// Neue Desktopgröße anfordern (Display Control). False, wenn der Server das nicht unterstützt –
    /// dann bleibt die Größe bis zur nächsten Verbindung.
    /// </summary>
    public bool Resize(int width, int height)
    {
        if (!_connected) return false;
        var (w, h) = RdpHelpers.NormalizeSize(width, height);
        ActiveStageOutputIterator outputs;
        lock (_stageLock)
        {
            if (_nativeDisposed || _stage is null) return false;
            if (w == _width && h == _height) return true;
            try
            {
                if (_stage.DisplayControlState != DisplayControlState.Ready) return false;
                if (_stage.EncodedResize((uint)w, (uint)h) is not { } o) return false;
                outputs = o;
            }
            catch (IronRdpException)
            {
                return false;
            }
        }
        _ = WriteResponseFramesAsync(outputs);
        return true;
    }

    private async Task WriteResponseFramesAsync(ActiveStageOutputIterator outputs)
    {
        var frames = new List<byte[]>();
        using (outputs)
        {
            while (!outputs.IsEmpty())
            {
                using var output = outputs.Next();
                if (output is null) break;
                if (output.EnumType == ActiveStageOutputType.ResponseFrame) frames.Add(ToBytes(output.ResponseFrame));
            }
        }
        foreach (var f in frames) await WriteAsync(f).ConfigureAwait(false);
    }

    // ───────────────────────────── Zwischenablage ─────────────────────────────

    private void ClipboardLoop()
    {
        var token = _cts.Token;
        var nextTimeouts = Environment.TickCount64 + 5000;
        while (!token.IsCancellationRequested && _cliprdr is { } cliprdr)
        {
            try
            {
                using var message = cliprdr.NextClipboardMessageTimeout(500);
                if (token.IsCancellationRequested) break;
                if (message is not null) SubmitClipboard(stage => stage.SubmitClipboardMessage(message));
                if (Environment.TickCount64 >= nextTimeouts)
                {
                    nextTimeouts = Environment.TickCount64 + 5000;
                    SubmitClipboard(stage => stage.DriveClipboardTimeouts());
                }
            }
            catch (IronRdpException)
            {
                // einzelne Zwischenablage-Fehler beenden die Sitzung nicht
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    private void SubmitClipboard(Func<ActiveStage, VecU8> submit)
    {
        byte[] bytes;
        lock (_stageLock)
        {
            if (_nativeDisposed || _stage is null || !_connected) return;
            using var frame = submit(_stage);
            bytes = ToBytes(frame);
        }
        if (bytes.Length > 0) _ = WriteAsync(bytes);
    }

    // ───────────────────────────── Trennen ─────────────────────────────

    /// <summary>Sauber abmelden bzw. trennen (Server beendet die Sitzung nicht, sie bleibt angemeldet).</summary>
    public async Task DisconnectAsync()
    {
        if (_connected)
        {
            try
            {
                ActiveStageOutputIterator? outputs = null;
                lock (_stageLock)
                {
                    if (!_nativeDisposed && _stage is not null) outputs = _stage.GracefulShutdown();
                }
                if (outputs is not null) await WriteResponseFramesAsync(outputs).ConfigureAwait(false);
                if (_readLoop is { } loop) await Task.WhenAny(loop, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Trennen ist best effort
            }
        }
        Dispose();
    }

    private void RaiseClosed(string? error)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        CloseError = error;
        Closed?.Invoke(error);
    }

    private void CloseTransport()
    {
        try { _ssl?.Dispose(); } catch (Exception) { }
        try { _tcp?.Dispose(); } catch (Exception) { }
    }

    private void DisposeNative()
    {
        lock (_stageLock)
        {
            if (_nativeDisposed) return;
            _nativeDisposed = true;
            _stage?.Dispose();
            _image?.Dispose();
            _stage = null;
            _image = null;
            _input = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _connected = false;
        Interlocked.Exchange(ref _closed, 1); // kein Closed-Ereignis nach bewusstem Schließen
        _cts.Cancel();
        CloseTransport();

        // Native Objekte erst freigeben, wenn Lese- und Zwischenablage-Schleife sicher beendet sind.
        var loop = _readLoop ?? Task.CompletedTask;
        var clipThread = _clipboardThread;
        var cliprdr = _cliprdr;
        _ = loop.ContinueWith(_ =>
        {
            clipThread?.Join(TimeSpan.FromSeconds(2));
            DisposeNative();
            cliprdr?.Dispose();
            _cts.Dispose();
        }, TaskScheduler.Default);
    }

    private static byte[] ToBytes(VecU8 vec)
    {
        using (vec)
        {
            var bytes = new byte[(int)vec.Size];
            if (bytes.Length > 0) vec.Fill(bytes);
            return bytes;
        }
    }
}
