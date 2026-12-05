using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using ITDesk.App.Services;

namespace ITDesk.App.Controls;

/// <summary>
/// Zeigt das Fenster eines fremden Programms (<see cref="EmbeddedAppWindow"/>) im Tab (Windows).
/// Verschwindet die Ansicht (Tab-Wechsel), wird das Fenster geparkt und beim Wiedereinblenden neu eingehängt.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class AppWindowHost : NativeControlHost
{
    public static readonly StyledProperty<EmbeddedAppWindow?> WindowProperty =
        AvaloniaProperty.Register<AppWindowHost, EmbeddedAppWindow?>(nameof(Window));

    private IPlatformHandle? _handle;
    private EmbeddedAppWindow? _attached;

    public EmbeddedAppWindow? Window
    {
        get => GetValue(WindowProperty);
        set => SetValue(WindowProperty, value);
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _handle = base.CreateNativeControlCore(parent);
        AttachWindow();
        return _handle;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        DetachWindow();
        _handle = null;
        base.DestroyNativeControlCore(control);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowProperty)
        {
            DetachWindow();
            AttachWindow();
        }
        else if (change.Property == BoundsProperty)
        {
            UpdateBounds();
        }
    }

    protected override void OnGotFocus(Avalonia.Input.FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        _attached?.Focus();
    }

    private void AttachWindow()
    {
        if (_handle is null || Window is not { } window) return;
        window.Attach(_handle.Handle);
        _attached = window;
        UpdateBounds();
        Avalonia.Threading.Dispatcher.UIThread.Post(UpdateBounds, Avalonia.Threading.DispatcherPriority.Background);
        // Qt (WinBox 4) übernimmt den geänderten Rahmen verzögert: Größe kurz danach noch einmal setzen.
        Avalonia.Threading.DispatcherTimer.RunOnce(UpdateBounds, TimeSpan.FromMilliseconds(400));
    }

    private void DetachWindow()
    {
        _attached?.Park();
        _attached = null;
    }

    private void UpdateBounds()
    {
        if (_attached is not { } window) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        window.SetBounds((int)Math.Round(Bounds.Width * scale), (int)Math.Round(Bounds.Height * scale));
    }
}
