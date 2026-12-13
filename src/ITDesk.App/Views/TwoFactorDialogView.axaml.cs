using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ITDesk.App.Views;

public partial class TwoFactorDialogView : UserControl
{
    public TwoFactorDialogView()
    {
        InitializeComponent();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        this.FindControl<Control>("First")?.Focus();
        (DataContext as ViewModels.TwoFactorDialogViewModel)?.AutoStartSecurityKey();
    }
}
