using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ITDesk.App.Views;

public partial class WinBoxMissingDialogView : UserControl
{
    public WinBoxMissingDialogView()
    {
        InitializeComponent();
    }

    // Erstes Eingabefeld fokussieren, sobald der Dialog erscheint.
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        this.FindControl<Control>("First")?.Focus();
    }
}
