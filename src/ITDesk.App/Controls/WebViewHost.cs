using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using ITDesk.Protocols.Web;

namespace ITDesk.App.Controls;

/// <summary>
/// Bettet einen <see cref="WebView2Browser"/> in die Oberfläche ein (Windows). Der Browser gehört dem Tab-ViewModel:
/// verschwindet die Ansicht (Tab-Wechsel), wird er nur geparkt und beim Wiedereinblenden neu eingehängt.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WebViewHost : NativeControlHost
{
    public static readonly StyledProperty<WebView2Browser?> BrowserProperty =
        AvaloniaProperty.Register<WebViewHost, WebView2Browser?>(nameof(Browser));

    private IPlatformHandle? _handle;
    private WebView2Browser? _attached;

    public WebView2Browser? Browser
    {
        get => GetValue(BrowserProperty);
        set => SetValue(BrowserProperty, value);
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _handle = base.CreateNativeControlCore(parent);
        AttachBrowser();
        return _handle;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        DetachBrowser();
        _handle = null;
        base.DestroyNativeControlCore(control);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BrowserProperty)
        {
            DetachBrowser();
            AttachBrowser();
        }
        else if (change.Property == BoundsProperty)
        {
            UpdateBounds();
        }
    }

    protected override void OnGotFocus(Avalonia.Input.FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (OperatingSystem.IsWindows()) _attached?.Focus();
    }

    private void AttachBrowser()
    {
        if (!OperatingSystem.IsWindows() || _handle is null || Browser is not { } browser) return;
        browser.Attach(_handle.Handle);
        _attached = browser;
        UpdateBounds();
        // Die native Größe steht erst nach dem nächsten Layoutdurchlauf fest.
        Avalonia.Threading.Dispatcher.UIThread.Post(UpdateBounds, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void DetachBrowser()
    {
        if (!OperatingSystem.IsWindows() || _attached is not { } browser) return;
        browser.Park();
        _attached = null;
    }

    private void UpdateBounds()
    {
        if (!OperatingSystem.IsWindows() || _attached is not { } browser) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        browser.SetBounds((int)Math.Round(Bounds.Width * scale), (int)Math.Round(Bounds.Height * scale));
    }
}
