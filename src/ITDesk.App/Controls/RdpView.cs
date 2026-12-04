using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using ITDesk.Protocols.Rdp;

namespace ITDesk.App.Controls;

/// <summary>Gegenstück des <see cref="RdpView"/> im ViewModel: liefert die Sitzung und nimmt Größe bzw. „neu verbinden“ entgegen.</summary>
public interface IRdpHost
{
    /// <summary>Aktuelle Sitzung (null, solange nicht verbunden).</summary>
    RdpSession? Session { get; }

    /// <summary>Sitzung wurde ersetzt (neu verbunden) oder entfernt.</summary>
    event Action? SessionChanged;

    bool IsOffline { get; }

    /// <summary>Sichtbare Größe des Controls in geräteunabhängigen Pixeln und Skalierungsfaktor der Oberfläche (HiDPI).</summary>
    void ViewSizeChanged(int width, int height, double scale);

    /// <summary>Windows-Taste, Alt+Tab usw. per Tastatur-Hook abfangen, solange die Ansicht den Fokus hat.</summary>
    bool CaptureSystemKeys { get; }

    /// <summary>Enter im getrennten Zustand.</summary>
    void RequestReconnect();
}

/// <summary>
/// Zeigt den Bildpuffer einer RDP-Sitzung (WriteableBitmap) und reicht Tastatur und Maus weiter.
/// Strg+Tab / Strg+Umschalt+Tab bleiben der App (Tabwechsel); Strg+Alt+Ende sendet Strg+Alt+Entf.
/// Auf HiDPI-Bildschirmen entspricht ein Server-Pixel einem physischen Pixel (der Server skaliert selbst).
/// </summary>
public sealed class RdpView : Control
{
    public static readonly StyledProperty<IRdpHost?> HostProperty =
        AvaloniaProperty.Register<RdpView, IRdpHost?>(nameof(Host));

    private readonly Lock _dirtyLock = new();
    private readonly DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private IRdpHost? _host;
    private RdpSession? _session;
    private WriteableBitmap? _bitmap;
    private RdpRect? _dirty;
    private bool _fullCopy = true;
    private int _flushQueued;
    private Cursor? _remoteCursor;
    private WriteableBitmap? _remoteCursorImage;
    private bool _suppressText;   // Text zur gerade gedrückten Taste ist schon als Scancode unterwegs
    private WindowBase? _window;
    private (int W, int H, double Scale) _reportedSize;

    public RdpView()
    {
        Focusable = true;
        ClipToBounds = true;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.MediumQuality);
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            ReportSize();
        };
    }

    public IRdpHost? Host
    {
        get => GetValue(HostProperty);
        set => SetValue(HostProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == HostProperty)
        {
            if (_host is not null) _host.SessionChanged -= OnSessionChanged;
            _host = change.GetNewValue<IRdpHost?>();
            if (_host is not null) _host.SessionChanged += OnSessionChanged;
            _reportedSize = default;
            AttachSession(_host?.Session);
            ReportSize();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as WindowBase;
        if (_window is not null)
        {
            _window.Deactivated += OnWindowDeactivated;
            _window.Activated += OnWindowActivated;
            _window.ScalingChanged += OnScalingChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_window is not null)
        {
            _window.Deactivated -= OnWindowDeactivated;
            _window.Activated -= OnWindowActivated;
            _window.ScalingChanged -= OnScalingChanged;
        }
        _window = null;
        if (OperatingSystem.IsWindows()) RdpKeyboardHook.Deactivate(this);
        _resizeTimer.Stop();
        _session?.ReleaseAll();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        _session?.ReleaseAll();
        UpdateKeyboardHook();
    }

    private void OnWindowActivated(object? sender, EventArgs e) => UpdateKeyboardHook();

    /// <summary>Fenster auf einen Bildschirm mit anderer Skalierung verschoben: neue Größe/Skalierung melden.</summary>
    private void OnScalingChanged(object? sender, EventArgs e)
    {
        InvalidateVisual();
        ReportSize();
    }

    // ───────────────────────────── Tastatur-Hook (Windows-Taste, Alt+Tab) ─────────────────────────────

    /// <summary>Hook nur, solange diese Ansicht den Fokus hat, das Fenster aktiv und die Sitzung verbunden ist.</summary>
    private void UpdateKeyboardHook()
    {
        var want = OperatingSystem.IsWindows() && _host is { CaptureSystemKeys: true } && _session is { IsConnected: true }
                   && IsKeyboardFocusWithin && _window is { IsActive: true };
        if (!OperatingSystem.IsWindows()) return;
        if (want) RdpKeyboardHook.Activate(this, SendHookedKey);
        else RdpKeyboardHook.Deactivate(this);
    }

    /// <summary>Vom Hook abgefangene Taste an den Server.</summary>
    private void SendHookedKey(RdpScancode key, bool pressed)
    {
        if (_session is { IsConnected: true } s) s.SendKey(key, pressed);
    }

    // ───────────────────────────── Sitzung & Bild ─────────────────────────────

    private void OnSessionChanged() => Dispatcher.UIThread.Post(() => AttachSession(_host?.Session));

    private void AttachSession(RdpSession? session)
    {
        if (ReferenceEquals(session, _session)) return;
        if (_session is { } old)
        {
            old.FrameUpdated -= OnFrameUpdated;
            old.DesktopResized -= OnDesktopResized;
            old.PointerChanged -= OnPointerChanged;
        }
        _session = session;
        if (session is not null)
        {
            session.FrameUpdated += OnFrameUpdated;
            session.DesktopResized += OnDesktopResized;
            session.PointerChanged += OnPointerChanged;
            lock (_dirtyLock) _fullCopy = true;
            QueueFlush();
            // Größe kann sich seit dem Verbindungsaufbau geändert haben
            _reportedSize = default;
            ReportSize();
        }
        SetRemoteCursor(null);
        UpdateKeyboardHook();
    }

    private void OnFrameUpdated(RdpRect rect)
    {
        lock (_dirtyLock) _dirty = _dirty is { } d ? d.Union(rect) : rect;
        QueueFlush();
    }

    private void OnDesktopResized(int width, int height)
    {
        lock (_dirtyLock) _fullCopy = true;
        QueueFlush();
    }

    private void QueueFlush()
    {
        if (Interlocked.Exchange(ref _flushQueued, 1) == 0)
            Dispatcher.UIThread.Post(Flush, DispatcherPriority.Render);
    }

    /// <summary>Geänderte Bereiche aus dem Sitzungspuffer in die Bitmap kopieren (UI-Thread).</summary>
    private void Flush()
    {
        Interlocked.Exchange(ref _flushQueued, 0);
        RdpRect? dirty;
        bool full;
        lock (_dirtyLock)
        {
            dirty = _dirty;
            full = _fullCopy;
            _dirty = null;
            _fullCopy = false;
        }
        if (_session is not { } s) return;
        int w = s.Width, h = s.Height;
        if (w <= 0 || h <= 0) return;

        if (_bitmap is null || _bitmap.PixelSize.Width != w || _bitmap.PixelSize.Height != h)
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            full = true;
        }
        if (!full && dirty is null) return;

        bool ok;
        using (var fb = _bitmap.Lock())
            ok = s.CopyTo(fb.Address, fb.RowBytes, w, h, full ? new RdpRect(0, 0, w - 1, h - 1) : dirty!.Value);
        if (!ok)
        {
            // Größe hat sich zwischendurch geändert – beim nächsten Durchlauf alles neu
            lock (_dirtyLock) _fullCopy = true;
            QueueFlush();
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (_bitmap is { } bmp)
            context.DrawImage(bmp, new Rect(0, 0, bmp.PixelSize.Width, bmp.PixelSize.Height), DestRect(bmp.PixelSize));
    }

    /// <summary>
    /// Zielrechteck: 1 Server-Pixel = 1 physisches Pixel (bei 100 % = 1 geräteunabhängiges Pixel); ist der Desktop größer
    /// als das Control (Größenänderung läuft noch oder wird vom Server nicht unterstützt), wird gleichmäßig verkleinert.
    /// </summary>
    private Rect DestRect(PixelSize size)
    {
        var dpi = RenderScaling();
        var scale = Math.Min(1.0 / dpi, Math.Min(Bounds.Width / size.Width, Bounds.Height / size.Height));
        if (scale <= 0 || double.IsNaN(scale)) scale = 1;
        return new Rect(0, 0, size.Width * scale, size.Height * scale);
    }

    // ───────────────────────────── Größe ─────────────────────────────

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        InvalidateVisual();
        // Erste Größe sofort melden (Verbindungsaufbau wartet darauf), weitere entprellt
        if (_reportedSize == default) ReportSize();
        else
        {
            _resizeTimer.Stop();
            _resizeTimer.Start();
        }
    }

    private double RenderScaling()
    {
        var s = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        return double.IsFinite(s) && s > 0 ? s : 1.0;
    }

    private void ReportSize()
    {
        if (_host is null || Bounds.Width < 1 || Bounds.Height < 1) return;
        var size = ((int)Math.Floor(Bounds.Width), (int)Math.Floor(Bounds.Height), RenderScaling());
        if (size == _reportedSize) return;
        _reportedSize = size;
        _host.ViewSizeChanged(size.Item1, size.Item2, size.Item3);
    }

    // ───────────────────────────── Zeiger ─────────────────────────────

    private void OnPointerChanged(RdpPointer pointer) => Dispatcher.UIThread.Post(() =>
    {
        if (ReferenceEquals(_session, null)) return;
        SetRemoteCursor(pointer);
    });

    private void SetRemoteCursor(RdpPointer? pointer)
    {
        var oldCursor = _remoteCursor;
        var oldImage = _remoteCursorImage;
        _remoteCursor = null;
        _remoteCursorImage = null;

        switch (pointer?.Kind)
        {
            case RdpPointerKind.Hidden:
                _remoteCursor = new Cursor(StandardCursorType.None);
                break;
            case RdpPointerKind.Bitmap when pointer.Rgba is { } rgba && pointer.Width > 0 && pointer.Height > 0
                                            && rgba.Length >= pointer.Width * pointer.Height * 4:
                try
                {
                    var img = new WriteableBitmap(new PixelSize(pointer.Width, pointer.Height), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Premul);
                    using (var fb = img.Lock())
                    {
                        var row = pointer.Width * 4;
                        for (var y = 0; y < pointer.Height; y++) Marshal.Copy(rgba, y * row, fb.Address + y * fb.RowBytes, row);
                    }
                    _remoteCursorImage = img;
                    _remoteCursor = new Cursor(img, new PixelPoint(Math.Clamp(pointer.HotspotX, 0, pointer.Width - 1), Math.Clamp(pointer.HotspotY, 0, pointer.Height - 1)));
                }
                catch (Exception)
                {
                    _remoteCursor = null;
                }
                break;
        }

        Cursor = _remoteCursor ?? Cursor.Default;
        oldCursor?.Dispose();
        oldImage?.Dispose();
    }

    private (int X, int Y)? ToRemote(Point p)
    {
        if (_bitmap is not { } bmp) return null;
        var dest = DestRect(bmp.PixelSize);
        if (dest.Width <= 0 || dest.Height <= 0) return null;
        var x = (int)((p.X - dest.X) * bmp.PixelSize.Width / dest.Width);
        var y = (int)((p.Y - dest.Y) * bmp.PixelSize.Height / dest.Height);
        return (Math.Clamp(x, 0, bmp.PixelSize.Width - 1), Math.Clamp(y, 0, bmp.PixelSize.Height - 1));
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_session is { IsConnected: true } s && ToRemote(e.GetPosition(this)) is { } pos) s.SendMouseMove(pos.X, pos.Y);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        e.Handled = true;
        if (_session is not { IsConnected: true } s) return;
        var point = e.GetCurrentPoint(this);
        if (ToRemote(point.Position) is { } pos) s.SendMouseMove(pos.X, pos.Y);
        if (Button(point.Properties.PointerUpdateKind) is { } b) s.SendMouseButton(b, true);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        e.Handled = true;
        if (_session is not { IsConnected: true } s) return;
        var point = e.GetCurrentPoint(this);
        if (ToRemote(point.Position) is { } pos) s.SendMouseMove(pos.X, pos.Y);
        if (Button(point.Properties.PointerUpdateKind) is { } b) s.SendMouseButton(b, false);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled = true;
        if (_session is not { IsConnected: true } s) return;
        if (e.Delta.Y != 0) s.SendWheel(true, RdpHelpers.WheelUnits(e.Delta.Y));
        // Avalonia: positives X = nach links; RDP: positiv = nach rechts
        if (e.Delta.X != 0) s.SendWheel(false, RdpHelpers.WheelUnits(-e.Delta.X));
    }

    private static RdpMouseButton? Button(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => RdpMouseButton.Left,
        PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => RdpMouseButton.Right,
        PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => RdpMouseButton.Middle,
        PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton1Released => RdpMouseButton.X1,
        PointerUpdateKind.XButton2Pressed or PointerUpdateKind.XButton2Released => RdpMouseButton.X2,
        _ => null,
    };

    // ───────────────────────────── Tastatur ─────────────────────────────

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _session?.ReleaseAll();
        UpdateKeyboardHook();
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        UpdateKeyboardHook();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;

        if (_session is not { IsConnected: true } s)
        {
            if (e.Key == Key.Enter && _host is { IsOffline: true } host)
            {
                host.RequestReconnect();
                e.Handled = true;
            }
            return;
        }

        // Tabwechsel bleibt bei IT-Desk (Strg ist schon beim Server gedrückt, Tab geht nicht hin)
        if (RdpKeyMap.IsAppShortcut(e.PhysicalKey, e.KeyModifiers)) return;

        if (RdpKeyMap.IsCtrlAltDelShortcut(e.PhysicalKey, e.KeyModifiers))
        {
            var del = new RdpScancode(0x53, true);
            s.SendKey(del, true);
            s.SendKey(del, false);
            e.Handled = true;
            return;
        }

        if (e.PhysicalKey == PhysicalKey.Pause)
        {
            // Strg+Pause = Untbr (E0 46), sonst Pause mit Präfix E1
            if ((e.KeyModifiers & KeyModifiers.Control) != 0)
            {
                var brk = new RdpScancode(0x46, true);
                s.SendKey(brk, true);
                s.SendKey(brk, false);
            }
            else s.SendPause();
            e.Handled = true;
            return;
        }

        if (RdpKeyMap.TryGetScancode(e.PhysicalKey, out var sc))
        {
            s.SendKey(sc, true);
            _suppressText = true;
            e.Handled = true; // auch Tab, Alt, F10: keine Fokus- oder Menüsteuerung der App
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        _suppressText = false;
        if (_session is not { IsConnected: true } s) return;
        if (RdpKeyMap.IsAppShortcut(e.PhysicalKey, e.KeyModifiers)) return;
        if (RdpKeyMap.TryGetScancode(e.PhysicalKey, out var sc))
        {
            s.SendKey(sc, false);
            e.Handled = true;
        }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (e.Handled || _session is not { IsConnected: true } s) return;
        // Text aus Tasten mit Scancode ist schon unterwegs; nur Text ohne physische Taste (Eingabemethode, Emoji-Auswahl) als Unicode senden.
        if (!_suppressText && !string.IsNullOrEmpty(e.Text))
            foreach (var c in e.Text)
                if (!char.IsControl(c)) s.SendUnicode(c);
        _suppressText = false;
        e.Handled = true;
    }
}
