using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ITDesk.App.Views;

public partial class RdpTabView : UserControl
{
    public RdpTabView() => InitializeComponent();

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        Display.Focus();
    }
}
