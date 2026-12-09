using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using ITDesk.App.ViewModels;
using ITDesk.App.Views;

namespace ITDesk.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            ITDesk.Data.Sqlite.ItDeskFile.ClientVersion = ITDesk.App.Services.UpdateService.Current.ToString();
            ITDesk.Data.Server.ServerDataSource.ClientVersion = ITDesk.Data.Sqlite.ItDeskFile.ClientVersion;
            ITDesk.Data.Server.ServerProviders.Register(ITDesk.Data.PostgreSql.PgProvider.Instance);
            ITDesk.Data.Server.ServerProviders.Register(ITDesk.Data.SqlServer.SqlProvider.Instance);
#if DEBUG
            var tour = ITDesk.App.Services.ScreenshotTour.TargetDirectory is not null;
            if (tour) ITDesk.App.Services.ScreenshotTour.PrepareSettings();
#endif
            var vm = new MainViewModel();
            var window = new MainWindow { DataContext = vm };
            vm.Host = window;
            desktop.Exit += (_, _) => vm.OnExit();
            var args = desktop.Args ?? [];

            // Erst das Startfenster; das Hauptfenster erscheint, wenn alles geladen ist oder ein Dialog nötig wird.
            var splashVm = new SplashViewModel();
            var splash = new SplashWindow { DataContext = splashVm };
            splash.Closed += (_, _) => splashVm.Stop();
            desktop.MainWindow = splash;
            var shown = false;
            void ShowMain()
            {
                if (shown) return;
                shown = true;
                window.Show();
                desktop.MainWindow = window; // vor dem Schließen umstellen, sonst beendet sich die App mit dem letzten Fenster
                // Beim Start immer in den Vordergrund: kurz „oben halten“, damit Windows das Fenster nicht hinter andere legt.
                window.Topmost = true;
                window.Activate();
                splash.Close();
                Avalonia.Threading.Dispatcher.UIThread.Post(() => window.Topmost = false, Avalonia.Threading.DispatcherPriority.Background);
            }
            vm.InteractionRequired += ShowMain;
            splash.Opened += async (_, _) =>
            {
                splash.Activate();
                var minimum = Task.Delay(SplashViewModel.MinimumDuration); // Logo bewusst eine Weile zeigen, nicht nur aufblitzen
                splashVm.MinimumShown = minimum;
                try { await vm.InitializeAsync(args, splashVm); }
                finally
                {
                    vm.InteractionRequired -= ShowMain;
                    if (!shown)
                    {
                        await minimum;
                        await splashVm.WaitUntilFullAsync(); // Balken sichtbar volllaufen lassen
                    }
                    ShowMain();
                }
#if DEBUG
                if (tour) await ITDesk.App.Services.ScreenshotTour.RunAsync(vm, window, () => desktop.Shutdown());
#endif
            };
            // Update hat sich bewährt, wenn das Fenster eine Weile stabil läuft (sonst Rückfall nach mehreren Abstürzen).
            window.Opened += (_, _) => _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => ITDesk.App.Services.VelopackUpdates.MarkHealthy(), TaskScheduler.Default);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
