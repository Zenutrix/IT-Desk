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

    public MainWindow()
    {
        InitializeComponent();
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
        if (Vm is not { HasDialog: false, SelectedTab: SshTabViewModel }) return;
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

    private void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;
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
