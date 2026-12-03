using Avalonia.Controls;
using Avalonia.Interactivity;
using ITDesk.App.ViewModels;

namespace ITDesk.App.Views;

public partial class ServerConnectDialogView : UserControl
{
    public ServerConnectDialogView() => InitializeComponent();

    // Bekannter Server (zuletzt verwendet / Standard): gleich ins Passwortfeld.
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        var name = DataContext is ServerConnectDialogViewModel { HasPreset: true } ? "PasswordBox" : "First";
        this.FindControl<Control>(name)?.Focus();
    }
}
