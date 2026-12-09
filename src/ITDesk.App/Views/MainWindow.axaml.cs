using Avalonia;
using Avalonia.Controls;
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

    public MainWindow()
    {
        InitializeComponent();
        NavTree.AddHandler(TextInputEvent, OnTreeTextInput, RoutingStrategies.Tunnel);
        // Drag & Drop im Baum: Drücken merken (vor der Auswahl), Ziehen erst ab ein paar Pixeln starten.
        NavTree.AddHandler(PointerPressedEvent, OnTreePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        NavTree.AddHandler(PointerMovedEvent, OnTreePointerMoved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        NavTree.AddHandler(PointerReleasedEvent, (_, _) => _dragPress = null, RoutingStrategies.Tunnel, handledEventsToo: true);
        NavTree.AddHandler(DragDrop.DragOverEvent, OnTreeDragOver);
        NavTree.AddHandler(DragDrop.DragLeaveEvent, (_, _) => SetDropHighlight(null));
        NavTree.AddHandler(DragDrop.DropEvent, OnTreeDrop);
        _typeAheadTimer.Tick += (_, _) => { _typeAheadTimer.Stop(); TypeAheadHint.IsVisible = false; };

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
        base.OnClosed(e);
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
        TypeAheadText.Foreground = hit < 0 ? Palette.Error : null;
        TypeAheadHint.IsVisible = true;
        _typeAheadTimer.Stop();
        _typeAheadTimer.Start();
        if (hit >= 0) RevealNode(all[hit]);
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
        for (var p = node.Parent; p is not null; p = p.Parent) p.IsExpanded = true;
        Vm!.SelectedNode = node;
        Dispatcher.UIThread.Post(() =>
        {
            var item = NavTree.GetVisualDescendants().OfType<TreeViewItem>().FirstOrDefault(t => ReferenceEquals(t.DataContext, node));
            item?.BringIntoView();
            item?.Focus();
        }, DispatcherPriority.Background);
    }

    private void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;
        if (e.Key == Key.Escape && TypeAheadHint.IsVisible)
        {
            _typeAhead = "";
            TypeAheadHint.IsVisible = false;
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
    }

    private async void OnTreePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragPress is not { } press || _dragNode is not { } node || Vm is not { } vm) return;
        if (!e.GetCurrentPoint(NavTree).Properties.IsLeftButtonPressed) { _dragPress = null; return; }
        var delta = e.GetPosition(NavTree) - _dragOrigin;
        if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold) return;
        _dragPress = null;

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
