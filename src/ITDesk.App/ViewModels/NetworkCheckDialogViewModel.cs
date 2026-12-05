using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

/// <summary>Kontextmenü „Netzwerk prüfen …“: Ping, TCP-Port und Traceroute zum Host eines Eintrags.</summary>
public sealed partial class NetworkCheckDialogViewModel : DialogViewModel
{
    private readonly string _host;
    private readonly int? _port;
    private CancellationTokenSource? _run;

    public NetworkCheckDialogViewModel(string name, string host, int? port)
    {
        Name = name;
        _host = host;
        _port = port;
        _ = RunAsync(trace: false);
    }

    public override string Title => "Netzwerk prüfen";
    public override string ConfirmText => "Schließen";
    public string Name { get; }
    public string Target => _port is { } p ? $"{_host} · Port {p}" : _host;
    public ObservableCollection<string> Lines { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RepeatCommand), nameof(TraceCommand))]
    public partial bool IsRunning { get; set; }

    private bool CanRun() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task Repeat() => RunAsync(trace: false);

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task Trace() => RunAsync(trace: true);

    private async Task RunAsync(bool trace)
    {
        _run?.Cancel();
        _run = new CancellationTokenSource();
        var ct = _run.Token;
        IsRunning = true;
        Lines.Clear();
        try
        {
            if (trace)
            {
                Lines.Add($"Traceroute zu {_host} (höchstens {NetworkProbe.MaxHops} Stationen):");
                await foreach (var line in NetworkProbe.TraceAsync(_host, ct)) Lines.Add(line);
            }
            else
            {
                Lines.Add($"Ping zu {_host}:");
                await foreach (var line in NetworkProbe.PingAsync(_host, ct: ct)) Lines.Add(line);
                if (_port is { } port)
                {
                    Lines.Add("");
                    Lines.Add(await NetworkProbe.CheckPortAsync(_host, port, ct));
                }
            }
        }
        catch (OperationCanceledException) { /* Dialog geschlossen */ }
        catch (Exception ex) { Lines.Add("Fehler: " + ex.Message); }
        finally
        {
            if (!ct.IsCancellationRequested) IsRunning = false;
        }
    }

    /// <summary>Beim Schließen laufende Prüfungen abbrechen.</summary>
    public void Stop() => _run?.Cancel();
}
