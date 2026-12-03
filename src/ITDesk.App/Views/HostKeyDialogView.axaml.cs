using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ITDesk.App.Views;

public partial class HostKeyDialogView : UserControl
{
    public HostKeyDialogView()
    {
        InitializeComponent();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        this.FindControl<Control>("First")?.Focus();
    }
}
