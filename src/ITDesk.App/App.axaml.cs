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
            var vm = new MainViewModel();
            var window = new MainWindow { DataContext = vm };
            vm.Host = window;
            desktop.Exit += (_, _) => vm.OnExit();
            var args = desktop.Args ?? [];

            // Erst das Startfenster; das Hauptfenster erscheint, wenn alles geladen ist oder ein Dialog nötig wird.
            var splashVm = new SplashViewModel();
            var splash = new SplashWindow { DataContext = splashVm };
            desktop.MainWindow = splash;
            var shown = false;
            void ShowMain()
            {
                if (shown) return;
                shown = true;
                window.Show();
                desktop.MainWindow = window; // vor dem Schließen umstellen, sonst beendet sich die App mit dem letzten Fenster
                splash.Close();
            }
            vm.InteractionRequired += ShowMain;
            splash.Opened += async (_, _) =>
            {
                var minimum = Task.Delay(TimeSpan.FromMilliseconds(600)); // nicht nur kurz aufblitzen
                try { await vm.InitializeAsync(args, splashVm); }
                finally
                {
                    vm.InteractionRequired -= ShowMain;
                    if (!shown) await minimum;
                    ShowMain();
                }
            };
            // Update hat sich bewährt, wenn das Fenster eine Weile stabil läuft (sonst Rückfall nach mehreren Abstürzen).
            window.Opened += (_, _) => _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => ITDesk.App.Services.VelopackUpdates.MarkHealthy(), TaskScheduler.Default);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
