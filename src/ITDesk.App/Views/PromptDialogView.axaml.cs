using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ITDesk.App.Views;

public partial class PromptDialogView : UserControl
{
    public PromptDialogView()
    {
        InitializeComponent();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        this.FindControl<Control>("First")?.Focus();
    }
}
