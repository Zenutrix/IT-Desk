using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ITDesk.App.ViewModels;

namespace ITDesk.App.Views;

public partial class ServerSetupDialogView : UserControl
{
    private ServerSetupDialogViewModel? _vm;

    public ServerSetupDialogView() => InitializeComponent();

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        FocusStep();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
        _vm = DataContext as ServerSetupDialogViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnVmChanged;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ServerSetupDialogViewModel.Step))
            Dispatcher.UIThread.Post(FocusStep, DispatcherPriority.Loaded);
    }

    /// <summary>Fokus auf das erste Eingabefeld des aktuellen Schritts.</summary>
    private void FocusStep()
    {
        var name = _vm?.Step switch
        {
            SetupStep.Account => "SetupPasswordBox",
            SetupStep.Server => "First",
            _ => null,
        };
        if (name is not null) this.FindControl<Control>(name)?.Focus();
    }
}
