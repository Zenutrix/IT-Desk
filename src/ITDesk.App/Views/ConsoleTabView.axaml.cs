using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ITDesk.App.Views;

/// <summary>Terminal-Tab für Telnet, seriell und Kommandozeilenprogramme.</summary>
public partial class ConsoleTabView : UserControl
{
    public ConsoleTabView()
    {
        InitializeComponent();
        First.HighlightRequested += async text =>
        {
            if (DataContext is ITDesk.App.ViewModels.ConsoleTabViewModel vm) await vm.HighlightTextAsync(text);
        };
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        this.FindControl<Control>("First")?.Focus();
    }
}
