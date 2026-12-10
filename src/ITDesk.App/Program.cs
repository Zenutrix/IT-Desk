using Avalonia;
using System;

namespace ITDesk.App;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // Velopack-Hooks (Installation/Deinstallation) und Rückfall nach fehlgeschlagenem Update – vor allem anderen.
        Services.VelopackUpdates.Startup();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        Services.VelopackUpdates.MarkHealthy(); // sauber beendet
    }

    private static bool SoftwareOnly => Environment.GetEnvironmentVariable("ITDESK_RENDER") == "software";

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // GPU-Rendering auf allen Plattformen, Software nur als Rückfall (fehlender Treiber, VM).
            // ITDESK_RENDER=software erzwingt CPU-Rendering, z. B. in VMs/RDP-Sitzungen ohne GPU.
            .With(new Win32PlatformOptions
            {
                RenderingMode = SoftwareOnly
                    ? [Win32RenderingMode.Software]
                    : [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
            })
            .With(new X11PlatformOptions
            {
                RenderingMode = SoftwareOnly
                    ? [X11RenderingMode.Software]
                    : [X11RenderingMode.Egl, X11RenderingMode.Glx, X11RenderingMode.Software],
            })
            .With(new AvaloniaNativePlatformOptions
            {
                RenderingMode = SoftwareOnly
                    ? [AvaloniaNativeRenderingMode.Software]
                    : [AvaloniaNativeRenderingMode.Metal, AvaloniaNativeRenderingMode.OpenGl, AvaloniaNativeRenderingMode.Software],
            })
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
