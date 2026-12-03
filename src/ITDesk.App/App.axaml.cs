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
            ITDesk.Data.PostgreSql.PgDataSource.ClientVersion = ITDesk.Data.Sqlite.ItDeskFile.ClientVersion;
            var vm = new MainViewModel();
            var window = new MainWindow { DataContext = vm };
            vm.Host = window;
            desktop.MainWindow = window;
            desktop.Exit += (_, _) => vm.OnExit();
            var args = desktop.Args ?? [];
            window.Opened += async (_, _) => await vm.InitializeAsync(args);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
