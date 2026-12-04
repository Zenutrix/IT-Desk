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
        _typeAheadTimer.Tick += (_, _) => { _typeAheadTimer.Stop(); TypeAheadHint.IsVisible = false; };

        // Umschalter: Ein Klick auf einen Eintrag (wechseln, hinzufügen, entfernen) schließt das Menü.
        if (SourceSwitcher.Flyout is Flyout { Content: Control content } flyout)
            content.AddHandler(Button.ClickEvent, (_, _) => flyout.Hide());
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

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
    }

    private void FocusActiveTerminal()
    {
        if (Vm is { HasDialog: false, SelectedTab: RdpTabViewModel })
        {
            this.GetVisualDescendants().OfType<RdpView>().FirstOrDefault(t => t.IsEffectivelyVisible)?.Focus();
            return;
        }
        if (Vm is not { HasDialog: false, SelectedTab: SshTabViewModel or ConsoleTabViewModel }) return;
        this.GetVisualDescendants().OfType<TerminalView>().FirstOrDefault(t => t.IsEffectivelyVisible)?.Focus();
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
