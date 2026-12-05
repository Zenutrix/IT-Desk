using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ITDesk.App.Services;

/// <summary>
/// Hauptfenster eines fremden Programms (z. B. WinBox) als Kindfenster in IT-Desk einhängen (nur Windows).
/// Rahmen und Titelleiste werden entfernt; ist der Tab nicht sichtbar, wird das Fenster unsichtbar „geparkt“.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class EmbeddedAppWindow
{
    private const int GwlStyle = -16, GwlExStyle = -20;
    // Erweiterte Randstile (Dialog-, Fenster-, Client- und statischer Rand).
    private const long WsExDlgModalFrame = 0x00000001, WsExWindowEdge = 0x00000100, WsExClientEdge = 0x00000200, WsExStaticEdge = 0x00020000;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010, SwpFrameChanged = 0x0020;
    private const long WsChild = 0x40000000, WsPopup = 0x80000000, WsCaption = 0x00C00000, WsThickFrame = 0x00040000,
        WsSysMenu = 0x00080000, WsMinimizeBox = 0x00020000, WsMaximizeBox = 0x00010000, WsVisible = 0x10000000;
    private const int SwHide = 0, SwShow = 5;
    private const uint WmClose = 0x0010;
    private static readonly IntPtr HwndMessage = new(-3);

    public EmbeddedAppWindow(IntPtr handle) => Handle = handle;

    public IntPtr Handle { get; }

    public bool IsAlive => IsWindow(Handle) != 0;

    /// <summary>In <paramref name="parent"/> einhängen, Rahmen entfernen und anzeigen.</summary>
    public void Attach(IntPtr parent)
    {
        if (!IsAlive) return;
        var style = (long)GetWindowLongPtrW(Handle, GwlStyle);
        style = (style & ~(WsPopup | WsCaption | WsThickFrame | WsSysMenu | WsMinimizeBox | WsMaximizeBox)) | WsChild | WsVisible;
        _ = SetWindowLongPtrW(Handle, GwlStyle, (IntPtr)style);
        var ex = (long)GetWindowLongPtrW(Handle, GwlExStyle);
        ex &= ~(WsExDlgModalFrame | WsExWindowEdge | WsExClientEdge | WsExStaticEdge);
        _ = SetWindowLongPtrW(Handle, GwlExStyle, (IntPtr)ex);
        _ = SetParent(Handle, parent);
        // Ohne FRAMECHANGED behält Windows den alten Rahmenbereich: das Programm zeichnet dann zu klein
        // (schwarze Streifen rechts und unten).
        _ = SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        _ = ShowWindow(Handle, SwShow);
    }

    /// <summary>Unsichtbar parken (Tab nicht aktiv). Das Programm läuft weiter.</summary>
    public void Park()
    {
        if (!IsAlive) return;
        _ = ShowWindow(Handle, SwHide);
        _ = SetParent(Handle, HwndMessage);
    }

    /// <summary>Größe in physischen Pixeln.</summary>
    public void SetBounds(int width, int height)
    {
        if (IsAlive)
            _ = SetWindowPos(Handle, IntPtr.Zero, 0, 0, Math.Max(width, 1), Math.Max(height, 1), SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    public void Focus()
    {
        if (IsAlive) _ = SetFocus(Handle);
    }

    /// <summary>Höflich schließen (wie das X des Fensters).</summary>
    public void RequestClose()
    {
        if (IsAlive) _ = PostMessageW(Handle, WmClose, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Hauptfenster des Prozesses abwarten (Programme zeigen es oft erst nach dem Start an).</summary>
    public static async Task<IntPtr> WaitForMainWindowAsync(Process process, TimeSpan timeout, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until && !ct.IsCancellationRequested)
        {
            process.Refresh();
            if (process.HasExited) return IntPtr.Zero;
            if (process.MainWindowHandle != IntPtr.Zero) return process.MainWindowHandle;
            await Task.Delay(200, ct);
        }
        return IntPtr.Zero;
    }

    // Klassisches DllImport (ohne unsicheren Code), nur blittbare Typen.
    [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr child, IntPtr newParent);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern int ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern int SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern int IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
