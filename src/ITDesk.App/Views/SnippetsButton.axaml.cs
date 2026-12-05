using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ITDesk.App.Controls;

namespace ITDesk.App.Views;

public partial class SnippetsButton : UserControl
{
    public SnippetsButton()
    {
        InitializeComponent();
        // Nach einem Klick im Menü: schließen und dem Terminal des Tabs den Fokus zurückgeben.
        FlyoutContent.AddHandler(Button.ClickEvent, (_, _) =>
        {
            // Erst nach dem Befehl schließen, sonst verliert die Schaltfläche ihre Command-Bindung.
            Dispatcher.UIThread.Post(() =>
            {
                Toggle.Flyout?.Hide();
                this.FindAncestorOfType<UserControl>()?.GetVisualDescendants().OfType<TerminalView>().FirstOrDefault()?.Focus();
            }, DispatcherPriority.Background);
        }, RoutingStrategies.Bubble);
    }
}
