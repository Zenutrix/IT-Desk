using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ITDesk.App.Views;

public partial class EntryDialogView : UserControl
{
    public EntryDialogView()
    {
        InitializeComponent();
    }

    // Erstes Eingabefeld fokussieren, sobald der Dialog erscheint.
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        this.FindControl<Control>("First")?.Focus();
    }

    // „Übernehmen“ im Passwort-Generator: Flyout schließen (der Befehl setzt das Passwort).
    // Erst nach dem Befehl schließen: Ein sofort geschlossenes Flyout nimmt dem Knopf den DataContext,
    // dann würde „Übernehmen“ nie ausgeführt.
    private void OnUseGeneratedPassword(object? sender, RoutedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            foreach (var b in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(this).OfType<Button>())
                if (b.Flyout is Flyout f && f.IsOpen) f.Hide();
        });
}
