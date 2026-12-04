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

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // ITDESK_RENDER=software: CPU-Rendering, z. B. in VMs/RDP-Sitzungen ohne GPU
            .With(new Win32PlatformOptions
            {
                RenderingMode = Environment.GetEnvironmentVariable("ITDESK_RENDER") == "software"
                    ? [Win32RenderingMode.Software]
                    : [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
            })
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
