using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ITDesk.App.Controls;
using ITDesk.App.Services;
using ITDesk.App.ViewModels;

namespace ITDesk.App.Views;

public partial class MainWindow : Window, IUiHost
{
    private static readonly FilePickerFileType ItDeskFileType = new("IT-Desk-Datei") { Patterns = ["*.itdesk"] };

    private string _typeAhead = "";
    private DateTime _typeAheadAt;
    private readonly DispatcherTimer _typeAheadTimer = new() { Interval = TimeSpan.FromMilliseconds(1400) };
    // Sprung erst nach kurzer Tipp-Pause; nur das Ziel des letzten Buchstabens wird aufgeklappt.
    private readonly DispatcherTimer _typeAheadReveal = new() { Interval = ITDesk.Core.TypeAhead.RevealDelay };
    private NodeViewModel? _typeAheadTarget;
    // Ordner, die die Sprungsuche selbst aufgeklappt hat (gelten nur bis zum nächsten Neuaufbau des Baums).
    private readonly List<FolderNodeViewModel> _typeAheadOpened = [];

    public MainWindow()
    {
        InitializeComponent();
        NavTree.AddHandler(TextInputEvent, OnTreeTextInput, RoutingStrategies.Tunnel);
        // Drag & Drop im Baum: Drücken merken (vor der Auswahl), Ziehen erst ab ein paar Pixeln starten.
        NavTree.AddHandler(PointerPressedEvent, OnTreePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        NavTree.AddHandler(PointerMovedEvent, OnTreePointerMoved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        NavTree.AddHandler(PointerReleasedEvent, OnTreePointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        NavTree.AddHandler(DragDrop.DragOverEvent, OnTreeDragOver);
        NavTree.AddHandler(DragDrop.DragLeaveEvent, (_, _) => SetDropHighlight(null));
        NavTree.AddHandler(DragDrop.DropEvent, OnTreeDrop);
        // Tab aus der Leiste aus dem Fenster ziehen = abdocken (eigenes Fenster, z. B. auf dem zweiten Bildschirm).
        SessionTabStrip.AddHandler(PointerPressedEvent, OnTabStripPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        SessionTabStrip.AddHandler(PointerMovedEvent, OnTabStripMoved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        SessionTabStrip.AddHandler(PointerReleasedEvent, (_, _) => _tabDrag = null, RoutingStrategies.Tunnel, handledEventsToo: true);
        _typeAheadTimer.Tick += (_, _) => { _typeAheadTimer.Stop(); TypeAheadHint.IsVisible = false; };
        _typeAheadReveal.Tick += (_, _) =>
        {
            _typeAheadReveal.Stop();
            if (_typeAheadTarget is { } target) { _typeAheadTarget = null; RevealNode(target); }
        };

        // Umschalter: Ein Klick auf einen Eintrag (wechseln, hinzufügen, entfernen) schließt das Menü.
        // Klick bzw. Fokus in einen Bereich der geteilten Ansicht macht dessen Tab zum aktiven.
        LeftPane.GotFocus += (_, _) => { if (Vm is { LeftTab: { } t } vm && vm.SelectedTab != t) vm.SelectedTab = t; };
        RightPane.GotFocus += (_, _) => { if (Vm is { SplitTab: { } t } vm && vm.SelectedTab != t) vm.SelectedTab = t; };

        if (SourceSwitcher.Flyout is Flyout { Content: Control content } flyout)
            // Erst nach dem Befehl schließen: Avalonia führt den Command nach dem Click-Ereignis aus; ein sofortiges
            // Schließen löst den Inhalt vom Fenster, die Command-Bindung wird leer und der Klick bewirkt nichts.
            content.AddHandler(Button.ClickEvent, (_, _) => Dispatcher.UIThread.Post(flyout.Hide));
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    /// <summary>Beim Öffnen des Umschalters die Erreichbarkeit der anderen Datenbanken sofort prüfen.</summary>
    private void OnSourceFlyoutOpened(object? sender, EventArgs e) => _ = Vm?.ProbeSourcesAsync();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (Vm is { } vm) vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // Nach einem Dialog bzw. Tabwechsel bekommt das Terminal des aktiven Tabs den Fokus zurück.
        if ((e.PropertyName == nameof(MainViewModel.HasDialog) && Vm?.HasDialog == false) || e.PropertyName == nameof(MainViewModel.SelectedTab))
            Dispatcher.UIThread.Post(FocusActiveTerminal, DispatcherPriority.Background);
        if (e.PropertyName == nameof(MainViewModel.IsSplit)) ApplySplitLayout();
    }

    private void FocusActiveTerminal()
    {
        // In der geteilten Ansicht sind zwei Sitzungen sichtbar: die des gewählten Tabs bekommt den Fokus.
        if (Vm is not { HasDialog: false, SelectedTab: { } tab }) return;
        if (tab is RdpTabViewModel)
        {
            this.GetVisualDescendants().OfType<RdpView>().FirstOrDefault(t => t.IsEffectivelyVisible && t.DataContext == tab)?.Focus();
            return;
        }
        if (tab is not (SshTabViewModel or ConsoleTabViewModel)) return;
        this.GetVisualDescendants().OfType<TerminalView>().FirstOrDefault(t => t.IsEffectivelyVisible && t.DataContext == tab)?.Focus();
    }

    /// <summary>Geteilte Ansicht: zwei gleich breite Bereiche mit Trennlinie, sonst nur der linke.</summary>
    private void ApplySplitLayout()
    {
        var split = Vm?.IsSplit == true;
        var cols = PaneGrid.ColumnDefinitions;
        cols[0].Width = new GridLength(1, GridUnitType.Star);
        cols[1].Width = split ? new GridLength(5) : new GridLength(0);
        cols[2].Width = split ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    protected override void OnClosed(EventArgs e)
    {
        Vm?.CloseAllSessions();
        foreach (var w in _sessionWindows.Values.ToList()) { w.ClosingByApp = true; w.Close(); }
        base.OnClosed(e);
    }

    // ---- Abgedockte Sitzungen ------------------------------------------------------------

    private readonly Dictionary<TabViewModel, SessionWindow> _sessionWindows = [];
    private TabViewModel? _tabDrag;

    public void ShowDetachedTab(TabViewModel tab, PixelPoint? screenPosition)
    {
        if (_sessionWindows.TryGetValue(tab, out var existing)) { existing.Activate(); return; }
        var window = new SessionWindow(tab, DataTemplates, Icon);
        if (screenPosition is { } p)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            // Fenster so, dass der Mauszeiger etwa auf seiner Titelleiste liegt.
            window.Position = new PixelPoint(p.X - 120, p.Y - 12);
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Position = new PixelPoint(Position.X + 60, Position.Y + 60);
        }
        window.Closed += (_, _) => _sessionWindows.Remove(tab);
        _sessionWindows[tab] = window;
        window.Show();
    }

    public void CloseDetachedTab(TabViewModel tab)
    {
        if (!_sessionWindows.Remove(tab, out var window)) return;
        window.ClosingByApp = true;
        if (!window.IsClosing) window.Close();
    }

    private void OnTabStripPressed(object? sender, PointerPressedEventArgs e)
    {
        _tabDrag = null;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null) return; // Schließen-Knopf
        if ((e.Source as Visual)?.FindAncestorOfType<TabItem>(includeSelf: true)?.DataContext is TabViewModel { CanDetach: true } tab)
            _tabDrag = tab;
    }

    private void OnTabStripMoved(object? sender, PointerEventArgs e)
    {
        if (_tabDrag is not { } tab || Vm is not { } vm) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { _tabDrag = null; return; }
        // Erst abdocken, wenn der Zeiger das Hauptfenster verlassen hat – Ziehen innerhalb bleibt ein normaler Klick.
        var pos = e.GetPosition(this);
        if (pos.X >= 0 && pos.Y >= 0 && pos.X <= Bounds.Width && pos.Y <= Bounds.Height) return;
        _tabDrag = null;
        vm.DetachTab(tab, this.PointToScreen(pos));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Esc schließt einen offenen Dialog
        if (e.Key == Key.Escape && Vm?.HasDialog == true)
        {
            Vm.CancelDialog();
            e.Handled = true;
            return;
        }
        // Alt+Buchstabe wählt einen Reiter der Befehlsleiste (Alt+S Start, Alt+D Datenquelle …)
        if (!e.Handled && e.KeyModifiers == KeyModifiers.Alt && Vm is { HasDialog: false } vm
            && e.Key is >= Key.A and <= Key.Z && vm.SelectRibbonTabByKey((char)('A' + (e.Key - Key.A))))
        {
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    private void OnTreeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm?.SelectedEntry is not null && Vm.ConnectCommand.CanExecute(null))
            Vm.ConnectCommand.Execute(null);
    }

    /// <summary>Lostippen im Baum: springt zum nächsten Ordner bzw. zur nächsten Sitzung, deren Name so beginnt.</summary>
    private void OnTreeTextInput(object? sender, TextInputEventArgs e)
    {
        if (Vm is not { } vm || string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;
        if (_typeAhead.Length == 0 && e.Text == " ") return;

        var now = DateTime.UtcNow;
        var isNew = now - _typeAheadAt > ITDesk.Core.TypeAhead.ResetAfter;
        _typeAhead = ITDesk.Core.TypeAhead.Append(_typeAhead, e.Text, _typeAheadAt, now);
        _typeAheadAt = now;
        e.Handled = true;

        var all = new List<NodeViewModel>();
        Flatten(vm.Nodes, all);
        var current = vm.SelectedNode is { } sel ? all.IndexOf(sel) : -1;
        var hit = ITDesk.Core.TypeAhead.FindNext(all.ConvertAll(n => n.Name), current, _typeAhead, advance: isNew);

        TypeAheadText.Text = _typeAhead;
        // Ohne Treffer rot, sonst wieder die geerbte Textfarbe. Nicht null setzen: null ist ein eigener Wert
        // (kein Pinsel) und überdeckt die geerbte Farbe, dann bleibt die Blase leer.
        if (hit < 0) TypeAheadText.Foreground = Palette.Error;
        else TypeAheadText.ClearValue(TextBlock.ForegroundProperty);
        TypeAheadHint.IsVisible = true;
        _typeAheadTimer.Stop();
        _typeAheadTimer.Start();
        if (hit < 0) return;
        _typeAheadTarget = all[hit];
        _typeAheadReveal.Stop();
        _typeAheadReveal.Start();
    }

    private static void Flatten(IEnumerable<NodeViewModel> nodes, List<NodeViewModel> into)
    {
        foreach (var n in nodes)
        {
            into.Add(n);
            Flatten(n.Children, into);
        }
    }

    /// <summary>Wählt einen Knoten aus, klappt seine Elternordner auf und scrollt ihn ins Bild.</summary>
    private void RevealNode(NodeViewModel node)
    {
        if (Vm is not { } vm) return;

        // Baum seit dem letzten Sprung neu aufgebaut? Dann gehören die gemerkten Ordner nicht mehr dazu.
        if (_typeAheadOpened.Count > 0 && !IsInTree(vm.Nodes, _typeAheadOpened[0])) _typeAheadOpened.Clear();

        var path = new List<FolderNodeViewModel>();
        for (var p = node.Parent; p is not null; p = p.Parent) path.Add(p);

        // Ordner früherer Sprünge wieder zuklappen: sonst wächst der sichtbare Baum mit jedem Buchstaben
        foreach (var folder in ITDesk.Core.TypeAhead.FoldersToCollapse(_typeAheadOpened, path))
        {
            folder.IsExpanded = false;
            _typeAheadOpened.Remove(folder);
        }
        // Von oben nach unten aufklappen; nur selbst geöffnete Ordner merken
        for (var i = path.Count - 1; i >= 0; i--)
        {
            if (path[i].IsExpanded) continue;
            path[i].IsExpanded = true;
            _typeAheadOpened.Add(path[i]);
        }

        vm.SelectedNode = node;
        Dispatcher.UIThread.Post(() =>
        {
            // Direkt über den Baum statt über alle Steuerelemente im Fenster suchen
            if (NavTree.TreeContainerFromItem(node) is not TreeViewItem item) return;
            item.Focus();
            CenterInTree(item);
            Flash(node);
        }, DispatcherPriority.Background);
    }

    /// <summary>Scrollt die Zeile in die Mitte des Baums (am Anfang und Ende so weit es geht).</summary>
    private void CenterInTree(TreeViewItem item)
    {
        // Nur die Kopfzeile zählt; bei aufgeklappten Ordnern umfasst das Element auch die Kinder.
        Visual row = item.GetVisualDescendants().OfType<Panel>().FirstOrDefault(p => "row".Equals(p.Tag)) ?? (Visual)item;
        if (NavTree.FindDescendantOfType<ScrollViewer>() is not { } sv || row.TranslatePoint(default, sv) is not { } pos)
        {
            item.BringIntoView();
            return;
        }
        var target = sv.Offset.Y + pos.Y + row.Bounds.Height / 2 - sv.Viewport.Height / 2;
        var max = Math.Max(0, sv.Extent.Height - sv.Viewport.Height);
        sv.Offset = sv.Offset.WithY(Math.Clamp(target, 0, max));
    }

    private readonly DispatcherTimer _flashTimer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private NodeViewModel? _flashNode;

    /// <summary>Lässt den Treffer kurz aufleuchten. Immer nur ein Knoten gleichzeitig.</summary>
    private void Flash(NodeViewModel node)
    {
        if (_flashNode is { } previous) previous.IsFlashing = false;
        _flashNode = node;
        node.IsFlashing = false; // gleicher Knoten erneut: Animation neu starten
        node.IsFlashing = true;
        _flashTimer.Stop();
        _flashTimer.Tick -= OnFlashDone;
        _flashTimer.Tick += OnFlashDone;
        _flashTimer.Start();
    }

    private void OnFlashDone(object? sender, EventArgs e)
    {
        _flashTimer.Stop();
        if (_flashNode is { } node) node.IsFlashing = false;
        _flashNode = null;
    }

    private static bool IsInTree(IEnumerable<NodeViewModel> roots, FolderNodeViewModel folder)
    {
        var top = folder;
        while (top.Parent is { } p) top = p;
        return roots.Contains(top);
    }

    private void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;
        // Tippen und gleich Enter (oder Pfeil, F2, Entf): erst zum Treffer springen, sonst träfe die Taste die alte Auswahl
        if (_typeAheadTarget is { } pending && e.Key is Key.Enter or Key.Up or Key.Down or Key.Left or Key.Right
                or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.F2 or Key.Delete or Key.Apps)
        {
            _typeAheadReveal.Stop();
            _typeAheadTarget = null;
            RevealNode(pending);
        }
        if (e.Key == Key.Escape && TypeAheadHint.IsVisible)
        {
            _typeAhead = "";
            TypeAheadHint.IsVisible = false;
            _typeAheadReveal.Stop(); // Esc bricht auch den ausstehenden Sprung ab
            _typeAheadTarget = null;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Space && _typeAhead.Length > 0 && DateTime.UtcNow - _typeAheadAt <= ITDesk.Core.TypeAhead.ResetAfter) return;
        switch (e.Key)
        {
            case Key.Enter when Vm.IsMultiSelection:
                if (Vm.OpenSelectionCommand.CanExecute(null)) Vm.OpenSelectionCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Enter when Vm.SelectedEntry is not null:
                Vm.ConnectCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Delete when Vm.SelectedNode is not null:
                Vm.DeleteCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    // ---- Mehrfachauswahl und Drag & Drop im Baum ------------------------------------------

    /// <summary>Kennung der Baum-Ziehaktion; die gezogenen Ids liegen in <see cref="_dragIds"/> (nur innerhalb des Programms).</summary>
    private static readonly DataFormat<string> TreeNodesFormat = DataFormat.CreateInProcessFormat<string>("itdesk-tree-nodes");

    private const double DragThreshold = 6;
    private PointerPressedEventArgs? _dragPress;
    private Point _dragOrigin;
    private NodeViewModel? _dragNode;
    private IReadOnlyList<Guid> _dragIds = [];
    private NodeViewModel? _dropHighlight;
    private NodeViewModel? _dropLine;
    /// <summary>Klick ohne Umschalt/Strg auf einen Teil einer Mehrfachauswahl: Auswahl erst beim Loslassen ändern, damit Ziehen alle mitnimmt.</summary>
    private NodeViewModel? _deferredSelect;

    private void OnTreeSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, NavTree)) return;
        Vm?.SetTreeSelection(NavTree.SelectedItems?.OfType<NodeViewModel>() ?? []);
    }

    private static NodeViewModel? NodeAt(object? source) =>
        (source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.DataContext as NodeViewModel;

    private void OnTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _dragPress = null;
        if (!e.GetCurrentPoint(NavTree).Properties.IsLeftButtonPressed || e.ClickCount > 1) return;
        if (NodeAt(e.Source) is not { } node) return;
        _dragPress = e;
        _dragNode = node;
        _dragOrigin = e.GetPosition(NavTree);

        // Sonst würde der Baum beim Drücken alles außer diesem Knoten abwählen, und gezogen würde nur einer.
        _deferredSelect = null;
        var mods = e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Meta);
        if (mods == KeyModifiers.None && Vm is { IsMultiSelection: true } vm && vm.TreeSelection.Contains(node)
            && (e.Source as Visual)?.FindAncestorOfType<ToggleButton>(includeSelf: true) is null)
        {
            _deferredSelect = node;
            NavTree.Focus();
            e.Handled = true;
        }
    }

    private void OnTreePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _dragPress = null;
        // Geklickt, nicht gezogen: jetzt wie gewohnt nur diesen Knoten auswählen.
        if (_deferredSelect is { } node)
        {
            _deferredSelect = null;
            NavTree.SelectedItem = node;
        }
    }

    private async void OnTreePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragPress is not { } press || _dragNode is not { } node || Vm is not { } vm) return;
        if (!e.GetCurrentPoint(NavTree).Properties.IsLeftButtonPressed) { _dragPress = null; return; }
        var delta = e.GetPosition(NavTree) - _dragOrigin;
        if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold) return;
        _dragPress = null;
        _deferredSelect = null;

        _dragIds = vm.DragIdsFor(node);
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(TreeNodesFormat, "nodes"));
        try
        {
            await DragDrop.DoDragDropAsync(press, transfer, DragDropEffects.Move);
        }
        catch (Exception)
        {
            // Ziehen nicht möglich (z. B. Maus schon losgelassen) – einfach ignorieren.
        }
        finally
        {
            _dragIds = [];
            SetDropHighlight(null);
        }
    }

    /// <summary>Wohin beim Loslassen: Zielordner, ggf. Nachbarknoten (davor/dahinter) und was hervorgehoben wird.</summary>
    private readonly record struct DropPlan(Guid? Target, Guid? Anchor, bool After, NodeViewModel? Highlight, NodeViewModel? LineNode, bool LineTop);

    /// <summary>Zeile (Vorlage mit Tag „row“) des Knotens unter dem Zeiger.</summary>
    private static Control? RowAt(object? source)
    {
        if (source is not Visual v) return null;
        if (v.FindAncestorOfType<Panel>(includeSelf: true) is { } p && FindRow(p) is { } direct) return direct;
        return v.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => Equals(c.Tag, "row"));
    }

    private static Control? FindRow(Visual start)
    {
        for (Visual? v = start; v is not null and not TreeViewItem; v = v.GetVisualParent())
            if (v is Control c && Equals(c.Tag, "row")) return c;
        return null;
    }

    /// <summary>
    /// Ablegen planen. Obere/untere Zeilenhälfte = davor/dahinter (nur wenn gleichartige Knoten gezogen werden),
    /// Mitte eines Ordners = hinein, freie Fläche = oberste Ebene.
    /// </summary>
    private bool TryGetDropTarget(DragEventArgs e, out DropPlan plan)
    {
        plan = default;
        if (Vm is not { } vm || _dragIds.Count == 0 || !e.DataTransfer.Contains(TreeNodesFormat)) return false;
        var node = NodeAt(e.Source);
        var row = node is null ? null : RowAt(e.Source);
        var y = row is null ? 0.5 : Math.Clamp(e.GetPosition(row).Y / Math.Max(1, row.Bounds.Height), 0, 1);
        switch (node)
        {
            case FolderNodeViewModel folder when vm.AllFolders(_dragIds) && (y < 0.3 || y > 0.7):
            {
                var parent = folder.Parent?.Id;
                plan = new DropPlan(parent, folder.Id, y > 0.7, folder.Parent, folder, y <= 0.7);
                return vm.CanPlaceNodes(_dragIds, parent, folder.Id);
            }
            case FolderNodeViewModel folder:
                plan = new DropPlan(folder.Id, null, false, folder, null, false);
                return vm.CanMoveNodes(_dragIds, folder.Id);
            case EntryNodeViewModel entry when vm.AllEntries(_dragIds):
            {
                var after = y >= 0.5;
                plan = new DropPlan(entry.Entry.FolderId, entry.Id, after, entry.Parent, entry, !after);
                return vm.CanPlaceNodes(_dragIds, entry.Entry.FolderId, entry.Id);
            }
            case EntryNodeViewModel entry:
                plan = new DropPlan(entry.Entry.FolderId, null, false, entry.Parent, null, false);
                return vm.CanMoveNodes(_dragIds, entry.Entry.FolderId);
            default:
                plan = new DropPlan(null, null, false, null, null, false);
                return vm.CanMoveNodes(_dragIds, null);
        }
    }

    private void OnTreeDragOver(object? sender, DragEventArgs e)
    {
        var ok = TryGetDropTarget(e, out var plan);
        e.DragEffects = ok ? DragDropEffects.Move : DragDropEffects.None;
        SetDropHighlight(ok ? plan.Highlight : null, ok ? plan.LineNode : null, plan.LineTop);
        if (ok && Vm is { } vm)
            vm.StatusText = plan.Anchor is null ? $"Loslassen verschiebt nach {vm.DropTargetName(plan.Target)}." : $"Loslassen sortiert in {vm.DropTargetName(plan.Target)} ein.";
        e.Handled = true;
    }

    private async void OnTreeDrop(object? sender, DragEventArgs e)
    {
        var ok = TryGetDropTarget(e, out var plan);
        var ids = _dragIds;
        SetDropHighlight(null);
        e.Handled = true;
        if (!ok || Vm is not { } vm) return;
        e.DragEffects = DragDropEffects.Move;
        await vm.DropNodesAsync(ids, plan.Target, plan.Anchor, plan.After);
    }

    private void SetDropHighlight(NodeViewModel? node, NodeViewModel? line = null, bool top = false)
    {
        if (_dropLine is not null && !ReferenceEquals(_dropLine, line)) _dropLine.DropLineTop = _dropLine.DropLineBottom = false;
        _dropLine = line;
        if (line is not null)
        {
            line.DropLineTop = top;
            line.DropLineBottom = !top;
        }
        if (ReferenceEquals(_dropHighlight, node)) return;
        if (_dropHighlight is not null) _dropHighlight.IsDropTarget = false;
        _dropHighlight = node;
        if (node is not null) node.IsDropTarget = true;
    }

    // ---- IUiHost ---------------------------------------------------------------------

    public async Task<string?> PickOpenFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "IT-Desk-Datei öffnen",
            AllowMultiple = false,
            FileTypeFilter = [ItDeskFileType, FilePickerFileTypes.All],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickSaveFileAsync(string suggestedName)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Neue IT-Desk-Datei anlegen",
            SuggestedFileName = suggestedName,
            DefaultExtension = "itdesk",
            FileTypeChoices = [ItDeskFileType],
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
    }

    public async Task<string?> PickDownloadTargetAsync(string suggestedName)
    {
        var start = await StorageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads);
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Datei speichern unter",
            SuggestedFileName = suggestedName,
            SuggestedStartLocation = start,
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
    }

    public async Task<IReadOnlyList<string>> PickFilesAsync(string title)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            FileTypeFilter = [FilePickerFileTypes.All],
        });
        return [.. files.Select(f => f.TryGetLocalPath()).OfType<string>()];
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickImportFileAsync(string title, string filterName, IReadOnlyList<string> patterns)
    {
        var start = await StorageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads);
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = start,
            FileTypeFilter = [new FilePickerFileType(filterName) { Patterns = patterns }, FilePickerFileTypes.All],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickAnyFileAsync(string title)
    {
        var start = await StorageProvider.TryGetFolderFromPathAsync(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh"));
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = start,
            FileTypeFilter = [FilePickerFileTypes.All],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task SetClipboardTextAsync(string? text)
    {
        if (Clipboard is { } cb) await cb.SetTextAsync(text ?? "");
    }

    public async Task<string?> GetClipboardTextAsync() =>
        Clipboard is { } cb ? await cb.TryGetTextAsync() : null;

    public void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }
}
