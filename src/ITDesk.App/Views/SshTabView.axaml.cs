using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ITDesk.App.Views;

public partial class SshTabView : UserControl
{
    public SshTabView()
    {
        InitializeComponent();
        First.HighlightRequested += async text =>
        {
            if (DataContext is ITDesk.App.ViewModels.SshTabViewModel vm) await vm.HighlightTextAsync(text);
        };
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        this.FindControl<Control>("First")?.Focus();
    }
}
