using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ITDesk.App.ViewModels;

namespace ITDesk.App.Views;

public partial class SftpTabView : UserControl
{
    public SftpTabView()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        List.DoubleTapped += OnDoubleTapped;
        List.KeyDown += OnListKeyDown;
    }

    private SftpTabViewModel? Vm => DataContext as SftpTabViewModel;

    protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DataContextProperty && Vm is { } vm)
        {
            vm.PropertyChanged += (_, e) =>
            {
                // Eingabefeld fokussieren, sobald „Neuer Ordner“/„Umbenennen“ erscheint.
                if (e.PropertyName == nameof(SftpTabViewModel.IsNaming) && vm.IsNaming)
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => { NameBox.Focus(); NameBox.SelectAll(); });
            };
        }
    }

    private async void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is { } vm && (e.Source as Control)?.DataContext is SftpRow row) await vm.OpenAsync(row);
    }

    private async void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Vm is { Selected: { } row } vm)
        {
            e.Handled = true;
            await vm.OpenAsync(row);
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) && Vm is { IsConnected: true, IsIdle: true }
            ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (Vm is not { } vm) return;
        var files = e.DataTransfer.TryGetFiles();
        if (files is null) return;
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count > 0) await vm.UploadFilesAsync(paths);
    }
}
