using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ITDesk.App.Views;

public partial class FolderPickerDialogView : UserControl
{
    public FolderPickerDialogView()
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
