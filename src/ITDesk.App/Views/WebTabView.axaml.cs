using Avalonia.Controls;
using Avalonia.Input;

namespace ITDesk.App.Views;

/// <summary>Eingebettete Webseite mit Adressleiste.</summary>
public partial class WebTabView : UserControl
{
    public WebTabView()
    {
        InitializeComponent();
        AddressBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || DataContext is not ITDesk.App.ViewModels.WebTabViewModel vm) return;
            vm.GoToAddressCommand.Execute(null);
            e.Handled = true;
        };
    }
}
