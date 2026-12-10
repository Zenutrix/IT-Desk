using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using ITDesk.App.Controls;
using ITDesk.App.ViewModels;

namespace ITDesk.App.Views;

/// <summary>
/// Abgedockte Sitzung in einem eigenen Fenster, z. B. auf einem zweiten Bildschirm. Die Sitzung selbst (Verbindung,
/// Terminalinhalt) lebt im ViewModel weiter; das Fenster zeigt nur dessen Ansicht.
/// Schließen über das X beendet die Sitzung wie das Schließen des Tabs, „Ins Hauptfenster“ holt sie zurück.
/// </summary>
public sealed class SessionWindow : Window
{
    private readonly TabViewModel _tab;

    /// <summary>true = Fenster wird vom Programm geschlossen (Zurückholen/Tab geschlossen), nicht vom Benutzer.</summary>
    public bool ClosingByApp { get; set; }

    /// <summary>Schließt sich gerade (dann nicht noch einmal <see cref="Window.Close()"/> aufrufen).</summary>
    public bool IsClosing { get; private set; }

    public SessionWindow(TabViewModel tab, IEnumerable<IDataTemplate> templates, WindowIcon? icon)
    {
        _tab = tab;
        DataTemplates.AddRange(templates);
        Icon = icon;
        Width = 1280;
        Height = 820;
        MinWidth = 480;
        MinHeight = 320;
        UpdateTitle();
        tab.PropertyChanged += OnTabChanged;

        var dock = new Button
        {
            Padding = new Thickness(8, 2),
            FontSize = 11,
            CornerRadius = new CornerRadius(5),
            Focusable = false,
            Command = tab.DockCommand,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new IconPath { Data = Icons.SplitRight, Width = 13, Height = 13 },
                    new TextBlock { Text = "Ins Hauptfenster", VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };
        ToolTip.SetTip(dock, "Sitzung wieder als Tab im Hauptfenster anzeigen");
        ToolTip.SetPlacement(dock, PlacementMode.Left);

        var bar = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#0E1A2B")),
            BorderBrush = new SolidColorBrush(Color.Parse("#1E3048")),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 2),
            Child = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { dock } },
        };
        DockPanel.SetDock(bar, Dock.Top);
        Content = new DockPanel { Children = { bar, new ContentControl { Content = tab } } };
    }

    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabViewModel.Title)) UpdateTitle();
    }

    private void UpdateTitle() => Title = $"{_tab.Title} – IT-Desk";

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        IsClosing = true;
        // Vom Benutzer geschlossen: wie „Tab schließen“ (die Sitzung wird getrennt).
        if (!ClosingByApp && _tab.IsDetached) _tab.CloseCommand.Execute(null);
    }

    protected override void OnClosed(EventArgs e)
    {
        _tab.PropertyChanged -= OnTabChanged;
        Content = null; // Ansicht lösen, damit sie im Hauptfenster neu entstehen kann
        base.OnClosed(e);
    }
}
