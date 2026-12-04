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
            desktop.MainWindow = window;
            desktop.Exit += (_, _) => vm.OnExit();
            var args = desktop.Args ?? [];
            window.Opened += async (_, _) => await vm.InitializeAsync(args);
            // Update hat sich bewährt, wenn das Fenster eine Weile stabil läuft (sonst Rückfall nach mehreren Abstürzen).
            window.Opened += (_, _) => _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => ITDesk.App.Services.VelopackUpdates.MarkHealthy(), TaskScheduler.Default);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
