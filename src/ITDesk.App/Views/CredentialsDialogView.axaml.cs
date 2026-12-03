using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ITDesk.App.Views;

public partial class CredentialsDialogView : UserControl
{
    public CredentialsDialogView()
    {
        InitializeComponent();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (this.FindControl<Control>("First") is { IsEffectivelyVisible: true } first) first.Focus();
        else this.FindControl<Control>("PasswordBox")?.Focus();
    }
}
