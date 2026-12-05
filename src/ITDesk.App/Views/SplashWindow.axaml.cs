using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace ITDesk.App.Views;

public partial class SplashWindow : Window
{
    /// <summary>Eckenradius der weichgezeichneten Fläche (geräteunabhängige Pixel).</summary>
    private const double BlurCornerRadius = 70;

    private readonly bool _blur = OperatingSystem.IsWindows();

    public SplashWindow()
    {
        InitializeComponent();
        if (_blur)
        {
            // Hintergrund unscharf zeichnen (Acryl ist deutlich stärker als einfacher Weichzeichner);
            // die Fensterform begrenzt das auf eine abgerundete Fläche ums Logo.
            TransparencyLevelHint = [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent];
            Glow.IsVisible = Rim.IsVisible = true;
            Opened += (_, _) => ApplyRoundShape();
            ScalingChanged += (_, _) => ApplyRoundShape();
        }
        UpdateLogo();
        ActualThemeVariantChanged += (_, _) => UpdateLogo();
    }

    /// <summary>Auf dunklem Grund die helle Logo-Variante (Vorgabe aus dem Logo-Paket).</summary>
    private void UpdateLogo()
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        LogoLight.IsVisible = !dark;
        LogoDark.IsVisible = dark;
        if (!_blur) return;
        // Kräftige Tönung über dem Weichzeichner: hebt das Logo deutlich vom Hintergrund ab.
        Background = new SolidColorBrush(dark ? Color.FromArgb(0x99, 0x0C, 0x10, 0x16) : Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
        // Heller Schein hinter dem Logo, nach außen auslaufend.
        var glow = dark ? Color.FromRgb(0x2A, 0x3A, 0x55) : Color.FromRgb(0xFF, 0xFF, 0xFF);
        Glow.Background = new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xB0, glow.R, glow.G, glow.B), 0),
                new GradientStop(Color.FromArgb(0x00, glow.R, glow.G, glow.B), 1),
            },
        };
        // Feiner Rand, damit die Fläche sich vom Desktop absetzt.
        Rim.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x40, 0x00, 0x00, 0x00));
    }

    /// <summary>Windows: Fenster auf ein abgerundetes Rechteck zuschneiden (auch den Weichzeichner).</summary>
    private void ApplyRoundShape()
    {
        if (!OperatingSystem.IsWindows() || TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == IntPtr.Zero) return;
        try
        {
            var scale = RenderScaling;
            var w = (int)Math.Round(ClientSize.Width * scale);
            var h = (int)Math.Round(ClientSize.Height * scale);
            var d = (int)Math.Round(BlurCornerRadius * 2 * scale);
            var region = CreateRoundRectRgn(0, 0, w + 1, h + 1, d, d);
            // Nach Erfolg gehört die Region dem Fenster; sonst selbst freigeben.
            if (region != IntPtr.Zero && SetWindowRgn(hwnd, region, 1) == 0) _ = DeleteObject(region);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { /* eckig lassen */ }
    }

    // Klassisches DllImport (ohne unsicheren Code), nur blittbare Typen.
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [DllImport("gdi32.dll")]
    private static extern int DeleteObject(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, int redraw);
}
