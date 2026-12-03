using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ITDesk.App.ViewModels;

namespace ITDesk.App.Views;

public partial class NewItemDialogView : UserControl
{
    public NewItemDialogView()
    {
        InitializeComponent();
    }

    // Suchfeld fokussieren, sobald der Dialog erscheint – sofort lostippen.
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        this.FindControl<Control>("First")?.Focus();
    }

    private void OnItemDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is NewItemDialogViewModel vm) vm.ConfirmCommand.Execute(null);
    }
}
